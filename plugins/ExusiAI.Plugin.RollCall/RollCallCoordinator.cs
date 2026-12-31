using ExusiAI.Extension.Abstractions;

namespace ExusiAI.Plugin.RollCall;

internal enum RollCallOperationOutcome { Applied, SaveFailed, NoChange, Rejected }

internal sealed record RollCallOperationResult(
    RollCallOperationOutcome Outcome,
    string? StudentName = null,
    string? Error = null,
    string? Warning = null)
{
    public bool Persisted => Outcome == RollCallOperationOutcome.Applied;
}

internal sealed record RollCallRosterResult(bool Replaced, string? Error = null, string? Warning = null);

internal sealed record RollCallRecoveryResult(bool Selected, bool Persisted, string? Error = null, string? Warning = null);

/// <summary>
/// 点名会话的唯一写入者：状态、加载结果、修订号与写队列都归插件会话所有。
/// 页面可以因 LRU 被淘汰重建，但都只看到同一个协调器；所有修改与保存经同一信号量串行，
/// 保存失败保留 dirty 内存状态等待重试，导入只在候选快照落盘成功后才切换当前名单。
/// 内部续体一律不捕获 UI 上下文，停机准备可从后台线程安全等待写队列。
/// </summary>
internal sealed class RollCallCoordinator : IDisposable
{
    private readonly IRollCallStore store;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object loadLock = new();
    private RollCallSession session = new(Array.Empty<RosterEntry>());
    private RollCallLoadResult? loadResult;
    private Task<RollCallLoadResult>? loadTask;
    private string archiveId = string.Empty;
    private long persistedRevision;
    private long currentRevision;
    private long completedSaves;
    private volatile bool dirty;
    private bool preservePrimaryBeforeSave;
    private volatile bool frozen;
    private volatile bool prepared;
    private volatile bool disposed;
    private readonly object preparationLock = new();
    private long preparationSequence;
    private long activePreparationId;
    private bool preparationCancelled;
    private Task<ExtensionStopPreparationResult>? inFlightPreparation;

    public RollCallCoordinator(IRollCallStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public RollCallSession Session => session;

    public RollCallLoadResult? LoadResult => loadResult;

    public bool HasUnsavedChanges => dirty;

    public bool IsFrozen => frozen;

    public bool IsPrepared => prepared;

    public bool IsEditable => !disposed && !frozen && !prepared && loadResult is { Status: RollCallLoadStatus.Loaded or RollCallLoadStatus.Empty };

    public string ArchiveId => archiveId;

    public long CurrentRevision => currentRevision;

    public long PersistedRevision => persistedRevision;

    public IReadOnlyList<RollCallRecoveryCandidate> Candidates => loadResult?.Candidates ?? Array.Empty<RollCallRecoveryCandidate>();

    /// <summary>单飞加载；页面重建时复用同一会话状态，不会从磁盘重载旧版本。</summary>
    public Task<RollCallLoadResult> EnsureLoadedAsync()
    {
        lock (loadLock)
        {
            return loadTask ??= LoadCoreAsync();
        }
    }

    public async Task<RollCallOperationResult> DrawAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reject = RejectReason();
            if (reject is not null) return new(RollCallOperationOutcome.Rejected, Error: reject);
            var chosen = session.DrawNext();
            if (chosen is null) return new(RollCallOperationOutcome.NoChange);
            BumpRevision();
            var save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
            return save.Success
                ? new(RollCallOperationOutcome.Applied, chosen.Name, null, save.Warning)
                : new(RollCallOperationOutcome.SaveFailed, chosen.Name, save.Error);
        }
        finally { gate.Release(); }
    }

    public async Task<RollCallOperationResult> MarkAbsentAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reject = RejectReason();
            if (reject is not null) return new(RollCallOperationOutcome.Rejected, Error: reject);
            if (!session.TryMarkCurrentAbsent()) return new(RollCallOperationOutcome.NoChange);
            var name = session.Current!.Name;
            BumpRevision();
            var save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
            return save.Success
                ? new(RollCallOperationOutcome.Applied, name, null, save.Warning)
                : new(RollCallOperationOutcome.SaveFailed, name, save.Error);
        }
        finally { gate.Release(); }
    }

    public async Task<RollCallOperationResult> UndoAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reject = RejectReason();
            if (reject is not null) return new(RollCallOperationOutcome.Rejected, Error: reject);
            var name = session.Current?.Name;
            if (!session.TryUndo()) return new(RollCallOperationOutcome.NoChange);
            BumpRevision();
            var save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
            return save.Success
                ? new(RollCallOperationOutcome.Applied, name, null, save.Warning)
                : new(RollCallOperationOutcome.SaveFailed, name, save.Error);
        }
        finally { gate.Release(); }
    }

    public async Task<RollCallOperationResult> ResetRoundAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reject = RejectReason();
            if (reject is not null) return new(RollCallOperationOutcome.Rejected, Error: reject);
            if (!session.HasRoundProgress) return new(RollCallOperationOutcome.NoChange);
            session.ResetRound();
            BumpRevision();
            var save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
            return save.Success
                ? new(RollCallOperationOutcome.Applied, null, null, save.Warning)
                : new(RollCallOperationOutcome.SaveFailed, null, save.Error);
        }
        finally { gate.Release(); }
    }

    /// <summary>导入：先把完整候选名单写盘（含新修订号），成功后才替换内存中的当前名单。</summary>
    public async Task<RollCallRosterResult> ReplaceRosterAsync(IReadOnlyList<RosterEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reject = RejectReason();
            if (reject is not null) return new RollCallRosterResult(false, reject);
            if (entries.Count == 0) return new RollCallRosterResult(false, "未解析出名单。");
            var candidate = new RollCallSession(entries);
            var candidateRevision = Math.Max(currentRevision, persistedRevision) + 1;
            var candidateArchiveId = string.IsNullOrWhiteSpace(archiveId) ? Guid.NewGuid().ToString("N") : archiveId;
            var snapshot = candidate.Snapshot() with
            {
                SchemaVersion = RollCallDocumentFormat.CurrentSchemaVersion,
                ArchiveId = candidateArchiveId,
                Revision = candidateRevision,
            };
            var save = await PersistLockedAsync(snapshot, cancellationToken).ConfigureAwait(false);
            if (!save.Success) return new RollCallRosterResult(false, save.Error);
            session = candidate;
            archiveId = candidateArchiveId;
            currentRevision = candidateRevision;
            persistedRevision = candidateRevision;
            dirty = false;
            preservePrimaryBeforeSave = false;
            Interlocked.Increment(ref completedSaves);
            loadResult = RollCallLoadResult.Loaded(snapshot, save.Warning);
            return new RollCallRosterResult(true, null, save.Warning);
        }
        finally { gate.Release(); }
    }

    /// <summary>重试把当前内存修订写回主目录；不会新建版本，也不会回退到更旧修订。返回 Applied 表示已落盘。</summary>
    public async Task<RollCallOperationResult> RetrySaveAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reject = RejectReason();
            if (reject is not null) return new(RollCallOperationOutcome.Rejected, Error: reject);
            if (!dirty || currentRevision <= persistedRevision)
            {
                if (currentRevision <= persistedRevision) dirty = false;
                return new(RollCallOperationOutcome.NoChange);
            }
            var save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
            return save.Success
                ? new(RollCallOperationOutcome.Applied, null, null, save.Warning)
                : new(RollCallOperationOutcome.SaveFailed, null, save.Error);
        }
        finally { gate.Release(); }
    }

    /// <summary>仅对“暂时不可读”或“损坏”状态重新读取；不重置内存里已有的未保存修改。</summary>
    public async Task<RollCallLoadResult?> RetryLoadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed || frozen || prepared) return loadResult;
            if (loadResult is null || loadResult.Status is not (RollCallLoadStatus.Unavailable or RollCallLoadStatus.Corrupt)) return loadResult;
            RollCallLoadResult result;
            try
            {
                result = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                result = new RollCallLoadResult(null, "无法读取已保存的名单：" + exception.Message) { Status = RollCallLoadStatus.Unavailable };
            }
            if (result.Status is RollCallLoadStatus.Loaded or RollCallLoadStatus.Empty)
            {
                await ApplyLoadResultLockedAsync(result).ConfigureAwait(false);
            }
            else
            {
                loadResult = result;
            }
            return loadResult;
        }
        finally { gate.Release(); }
    }

    /// <summary>NeedsChoice：由用户明确选择一份已验证候选；选中后写回主目录，成功才清除歧义状态。</summary>
    public async Task<RollCallRecoveryResult> SelectRecoveryCandidateAsync(RollCallRecoveryCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed) return new RollCallRecoveryResult(false, false, "点名会话已释放。");
            if (frozen || prepared) return new RollCallRecoveryResult(false, false, "点名数据正在保存或等待停止，暂时不能切换存档。");
            if (loadResult is null || loadResult.Status != RollCallLoadStatus.NeedsChoice
                || !loadResult.Candidates.Contains(candidate))
            {
                return new RollCallRecoveryResult(false, false, "当前没有可选择的恢复候选。");
            }

            var chosen = new RollCallSession(candidate.Snapshot);
            session = chosen;
            archiveId = candidate.IsLegacy ? string.Empty : candidate.ArchiveId;
            persistedRevision = candidate.IsLegacy ? 0 : candidate.Revision;
            currentRevision = persistedRevision;
            dirty = true;
            // 若选择的是旧恢复副本，主目录可能已有另一份有效名单：写回前先改名保留，不能直接覆盖。
            preservePrimaryBeforeSave = candidate.Source == RollCallCandidateSource.RecoveryCopy;
            BumpRevision();
            var save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
            if (save.Success)
            {
                var message = string.IsNullOrWhiteSpace(save.Warning) ? null : save.Warning;
                loadResult = RollCallLoadResult.Loaded(session.Snapshot() with
                {
                    SchemaVersion = RollCallDocumentFormat.CurrentSchemaVersion,
                    ArchiveId = archiveId,
                    Revision = currentRevision,
                }, message);
                return new RollCallRecoveryResult(true, true, null, save.Warning);
            }

            loadResult = new RollCallLoadResult(session.Snapshot(), "已选择该存档，但写回主存档失败：" + (save.Error ?? "未知错误") + "。当前修改仅本次会话有效。")
            {
                Status = RollCallLoadStatus.Loaded,
            };
            return new RollCallRecoveryResult(true, false, save.Error, loadResult.Warning);
        }
        finally { gate.Release(); }
    }

    /// <summary>Corrupt：用户明确选择保留损坏文件（改名为 session.previous-*）后从空名单开始，绝不静默删除。</summary>
    public async Task<RollCallRecoveryResult> IgnoreCorruptAndStartFreshAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed) return new RollCallRecoveryResult(false, false, "点名会话已释放。");
            if (frozen || prepared) return new RollCallRecoveryResult(false, false, "点名数据正在保存或等待停止，暂时不能重置存档。");
            if (loadResult is null || loadResult.Status != RollCallLoadStatus.Corrupt)
                return new RollCallRecoveryResult(false, false, "当前没有需要忽略的损坏存档。");
            string? error;
            try
            {
                error = await store.PreserveExistingFilesAsync(true, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }
            if (error is not null) return new RollCallRecoveryResult(false, false, "无法保留损坏的存档文件：" + error);
            session = new RollCallSession(Array.Empty<RosterEntry>());
            archiveId = string.Empty;
            persistedRevision = 0;
            currentRevision = 0;
            dirty = false;
            preservePrimaryBeforeSave = false;
            loadResult = RollCallLoadResult.Empty;
            return new RollCallRecoveryResult(true, true, null, "原损坏文件已改名保留，可重新导入名单。");
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// 停机屏障：先冻结新修改，再等待写队列真实尾部任务；仍有 dirty 时在同一预算内重试最后一份内存快照。
    /// 超时/失败不丢底层写任务也不取消已开始写入，宿主应调用 CancelStopPreparation 恢复编辑。
    /// </summary>
    public Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        Task<ExtensionStopPreparationResult>? previous;
        long id;
        lock (preparationLock)
        {
            if (disposed) return Task.FromResult(ExtensionStopPreparationResult.NoChanges);
            if (prepared)
            {
                return Task.FromResult(dirty
                    ? ExtensionStopPreparationResult.Failed("点名名单仍有未保存的修改。")
                    : ExtensionStopPreparationResult.NoChanges);
            }

            // 每次准备都有独立编号与所有权：取消或超时只作废该编号，迟到任务不得重新冻结或提交更新一轮的状态。
            id = ++preparationSequence;
            activePreparationId = id;
            preparationCancelled = false;
            frozen = true;
            previous = inFlightPreparation;
        }

        var task = PrepareCoreAsync(id, previous, cancellationToken);
        lock (preparationLock)
        {
            if (activePreparationId == id) inFlightPreparation = task;
        }
        return task;
    }

    private async Task<ExtensionStopPreparationResult> PrepareCoreAsync(long id,
        Task<ExtensionStopPreparationResult>? previous, CancellationToken cancellationToken)
    {
        var savesAtFreeze = Interlocked.Read(ref completedSaves);
        try
        {
            // 仍在执行的上一轮准备（包括已超时但尚未退出的写盘）必须先收尾；随后再竞争唯一写门。
            if (previous is not null) await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExtensionStopPreparationResult.TimedOut("等待点名名单保存或上一轮准备收尾超时；修改仍在内存中，可取消退出后重试。");
        }
        catch (Exception exception)
        {
            return RollCallStaleOrFailed(id, "等待上一轮点名名单停机准备失败：" + exception.Message);
        }

        try
        {
            if (disposed) return ExtensionStopPreparationResult.NoChanges;
            if (!IsPreparationOwner(id))
                return ExtensionStopPreparationResult.TimedOut("本次点名停机准备已超时、被取消或被更新的准备取代。");
            if (dirty && currentRevision > persistedRevision)
            {
                RollCallSaveResult save;
                try
                {
                    save = await SaveCurrentLockedAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (IsPreparationOwner(id))
                        return ExtensionStopPreparationResult.TimedOut("点名名单写入超时，尚未确认落盘；可取消退出后重试。");
                    return ExtensionStopPreparationResult.Failed("本次点名停机准备已失效；未提交冻结状态。");
                }
                catch (Exception exception)
                {
                    save = RollCallSaveResult.Failed(exception.Message);
                }

                // 写盘真实结果（persistedRevision / dirty / 实际文件）已由 SaveCurrentLockedAsync 推进；
                // 但只有仍持有当前编号的任务才能提交 prepared，取消后的成功或失败结果都不得改写新一轮状态。
                if (!TryCommitPrepared(id))
                {
                    return ExtensionStopPreparationResult.Failed(save.Success
                        ? "本次点名停机准备已超时或被取消/取代；写盘已由该任务完成，但不再提交本次冻结。"
                        : "本次点名停机准备已超时或被取消/取代；旧失败结果不得解除或改变更新一轮的冻结。");
                }
                if (!save.Success) return ExtensionStopPreparationResult.Failed("点名名单保存失败：" + (save.Error ?? "未知错误"));
                return ExtensionStopPreparationResult.Persisted;
            }

            if (!TryCommitPrepared(id))
                return ExtensionStopPreparationResult.Failed("本次点名停机准备已失效；未提交冻结状态。");
            if (Interlocked.Read(ref completedSaves) != savesAtFreeze)
                return ExtensionStopPreparationResult.Persisted;
            return ExtensionStopPreparationResult.NoChanges;
        }
        finally { gate.Release(); }
    }

    private bool IsPreparationOwner(long id)
    {
        lock (preparationLock)
        {
            return !disposed && frozen && activePreparationId == id && !preparationCancelled;
        }
    }

    /// <summary>只有仍是当前所有权编号时才可原子提交 prepared；与 CancelStopPreparation 使用同一把锁，杜绝取消后迟到重冻结。</summary>
    private bool TryCommitPrepared(long id)
    {
        lock (preparationLock)
        {
            if (disposed || !frozen || activePreparationId != id || preparationCancelled)
                return false;
            prepared = true;
            return true;
        }
    }

    private ExtensionStopPreparationResult RollCallStaleOrFailed(long id, string error) =>
        IsPreparationOwner(id)
            ? ExtensionStopPreparationResult.Failed(error)
            : ExtensionStopPreparationResult.Failed("本次点名停机准备已失效；" + error);

    public void CancelStopPreparation()
    {
        // 取消只作用于当前编号：落盘结果仍有效，但解除冻结让用户继续修改；持有旧编号的迟到任务从此不能提交任何状态。
        lock (preparationLock)
        {
            if (disposed) return;
            prepared = false;
            frozen = false;
            preparationCancelled = true;
            activePreparationId = 0;
        }
    }

    public void Dispose()
    {
        lock (preparationLock)
        {
            disposed = true;
            prepared = false;
            frozen = false;
            activePreparationId = 0;
        }
    }

    private string? RejectReason()
    {
        if (disposed) return "点名会话已释放。";
        if (prepared) return "点名数据已停止，暂时不能修改。";
        if (frozen) return "点名数据正在保存或等待停止，暂时不能修改。";
        if (loadResult is null) return "名单尚未载入完成。";
        return loadResult.Status switch
        {
            RollCallLoadStatus.Loaded or RollCallLoadStatus.Empty => null,
            RollCallLoadStatus.NeedsChoice => "请先选择要恢复的名单存档。",
            RollCallLoadStatus.Corrupt => "名单存档损坏，请先选择保留损坏文件并新建名单。",
            RollCallLoadStatus.Unavailable => "名单存档暂时不可读，请先重试读取。",
            _ => "名单当前不可编辑。",
        };
    }

    private async Task<RollCallLoadResult> LoadCoreAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return new RollCallLoadResult(null, "点名会话已释放。") { Status = RollCallLoadStatus.Unavailable };
            RollCallLoadResult result;
            try
            {
                result = await store.LoadAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                result = new RollCallLoadResult(null, "无法读取已保存的名单：" + exception.Message) { Status = RollCallLoadStatus.Unavailable };
            }
            await ApplyLoadResultLockedAsync(result).ConfigureAwait(false);
            return loadResult!;
        }
        finally { gate.Release(); }
    }

    private async Task ApplyLoadResultLockedAsync(RollCallLoadResult result)
    {
        loadResult = result;
        dirty = false;
        preservePrimaryBeforeSave = false;
        if (result.Snapshot is null)
        {
            session = new RollCallSession(Array.Empty<RosterEntry>());
            archiveId = string.Empty;
            persistedRevision = 0;
            currentRevision = 0;
            return;
        }

        session = new RollCallSession(result.Snapshot);
        archiveId = result.Snapshot.ArchiveId ?? string.Empty;
        persistedRevision = result.Snapshot.Revision;
        currentRevision = persistedRevision;
        if (!result.NeedsPrimaryRepair) return;

        dirty = true;
        preservePrimaryBeforeSave = result.PreservePrimaryBeforeSave;
        if (string.IsNullOrWhiteSpace(archiveId)) archiveId = Guid.NewGuid().ToString("N");
        currentRevision = persistedRevision + 1;
        var save = await SaveCurrentLockedAsync(CancellationToken.None).ConfigureAwait(false);
        if (save.Success)
        {
            var message = ((result.Warning ?? string.Empty).Trim() + " 已写回主存档。").Trim();
            loadResult = RollCallLoadResult.Loaded(session.Snapshot() with
            {
                SchemaVersion = RollCallDocumentFormat.CurrentSchemaVersion,
                ArchiveId = archiveId,
                Revision = currentRevision,
            }, save.Warning is null ? message : message + " " + save.Warning);
        }
        else
        {
            var message = (result.Warning ?? string.Empty).Trim() + " 恢复副本尚未写回主存档：" + (save.Error ?? "未知错误") + "。当前修改仅本次会话有效。";
            loadResult = new RollCallLoadResult(session.Snapshot() with
            {
                SchemaVersion = RollCallDocumentFormat.CurrentSchemaVersion,
                ArchiveId = archiveId,
                Revision = currentRevision,
            }, message.Trim())
            {
                Status = RollCallLoadStatus.Loaded,
            };
        }
    }

    private void BumpRevision()
    {
        if (currentRevision < persistedRevision) currentRevision = persistedRevision;
        currentRevision++;
        dirty = true;
    }

    private async Task<RollCallSaveResult> SaveCurrentLockedAsync(CancellationToken cancellationToken)
    {
        if (currentRevision <= persistedRevision)
        {
            dirty = false;
            return RollCallSaveResult.Saved();
        }
        if (string.IsNullOrWhiteSpace(archiveId)) archiveId = Guid.NewGuid().ToString("N");
        var snapshot = session.Snapshot() with
        {
            SchemaVersion = RollCallDocumentFormat.CurrentSchemaVersion,
            ArchiveId = archiveId,
            Revision = currentRevision,
        };
        var save = await PersistLockedAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (save.Success)
        {
            persistedRevision = currentRevision;
            dirty = false;
            Interlocked.Increment(ref completedSaves);
            loadResult = RollCallLoadResult.Loaded(snapshot, save.Warning);
        }
        else
        {
            dirty = true;
        }
        return save;
    }

    private async Task<RollCallSaveResult> PersistLockedAsync(RollCallSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (preservePrimaryBeforeSave)
        {
            string? preserveError;
            try
            {
                preserveError = await store.PreserveExistingFilesAsync(false, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                preserveError = exception.Message;
            }
            if (preserveError is not null) return RollCallSaveResult.Failed("无法先保留原主存档：" + preserveError);
            preservePrimaryBeforeSave = false;
        }

        try
        {
            return await store.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return RollCallSaveResult.Failed(exception.Message);
        }
    }
}
