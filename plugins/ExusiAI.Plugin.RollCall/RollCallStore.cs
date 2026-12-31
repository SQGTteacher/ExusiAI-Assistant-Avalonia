using System.Globalization;
using System.Text.Json;

namespace ExusiAI.Plugin.RollCall;

internal enum RollCallLoadStatus { Empty, Loaded, NeedsChoice, Unavailable, Corrupt }

internal enum RollCallCandidateSource { Primary, RecoveryCopy }

internal sealed record RollCallRecoveryCandidate(
    RollCallCandidateSource Source,
    RollCallSnapshot Snapshot,
    string ArchiveId,
    long Revision,
    bool IsLegacy)
{
    public string SourceText => Source == RollCallCandidateSource.Primary ? "主存档" : "旧恢复副本";

    public int StudentCount => Snapshot.Students?.Count ?? 0;

    public int ProcessedCount => Snapshot.Students?.Count(student => student.Status is RollCallStatus.Called or RollCallStatus.Absent) ?? 0;

    public string DisplayText => SourceText + " · " + StudentCount.ToString(CultureInfo.InvariantCulture)
        + " 人 · 已处理 " + ProcessedCount.ToString(CultureInfo.InvariantCulture)
        + " · " + (IsLegacy ? "旧版存档" : "修订 " + Revision.ToString(CultureInfo.InvariantCulture));
}

internal sealed record RollCallLoadResult(RollCallSnapshot? Snapshot, string? Warning)
{
    public RollCallLoadStatus Status { get; init; } = RollCallLoadStatus.Loaded;

    /// <summary>NeedsChoice 时列出所有已验证的候选；只用于用户明确选择，不能按顺序自动采用。</summary>
    public IReadOnlyList<RollCallRecoveryCandidate> Candidates { get; init; } = Array.Empty<RollCallRecoveryCandidate>();

    /// <summary>加载到的是主存档之外的较新/唯一恢复副本，应尽快把同一状态写回主目录。</summary>
    public bool NeedsPrimaryRepair { get; init; }

    /// <summary>主存档损坏但被恢复副本替代：首次写回前必须把损坏原件改名保留。</summary>
    public bool PreservePrimaryBeforeSave { get; init; }

    public static RollCallLoadResult Empty { get; } = new(null, null) { Status = RollCallLoadStatus.Empty };

    public static RollCallLoadResult Loaded(RollCallSnapshot snapshot, string? warning = null) =>
        new(snapshot, warning) { Status = RollCallLoadStatus.Loaded };
}

internal sealed record RollCallSaveResult(bool Success, string? Error, string? Warning = null)
{
    public static RollCallSaveResult Saved(string? warning = null) => new(true, null, warning);
    public static RollCallSaveResult Failed(string error) => new(false, error);
}

internal interface IRollCallStore
{
    Task<RollCallLoadResult> LoadAsync(CancellationToken cancellationToken = default);

    Task<RollCallSaveResult> SaveAsync(RollCallSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>把现有会话存档改名保留（不删除、不覆盖）；返回 null 表示成功，否则为错误信息。</summary>
    Task<string?> PreserveExistingFilesAsync(bool includeRecoveryCopies, CancellationToken cancellationToken = default);
}

/// <summary>
/// 名单只写入第一个目录（用户私有持久目录）。其余目录仅作为旧版本遗留的只读恢复候选：
/// 不再自动回退写入共享临时目录，也不会因为顺序或文件时间戳遮蔽较新的同一存档。
/// 必须与宿主 AppPaths 共用 EXUSIAI_DATA_ROOT 覆盖约定。
/// </summary>
internal sealed class FileRollCallStore : IRollCallStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly Func<string[]> directories;

    public FileRollCallStore(Func<string[]>? directories = null)
    {
        this.directories = directories ?? (() => RollCallStore.Directories);
    }

    private enum ReadState { Missing, Unavailable, Content }

    private sealed record FileReadOutcome(ReadState State, string? Text, string? Error);

    private sealed record CandidateRead(
        bool IoFailure,
        string? IoError,
        RollCallRecoveryCandidate? Candidate,
        string? Problem);

    public async Task<RollCallLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        var dirs = directories();
        if (dirs.Length == 0)
        {
            return new RollCallLoadResult(null, "无法读取已保存的名单：没有可用的点名数据目录。") { Status = RollCallLoadStatus.Corrupt };
        }

        var primary = await ReadCandidateAsync(Path.Combine(dirs[0], RollCallDocumentFormat.FileName), RollCallCandidateSource.Primary, cancellationToken).ConfigureAwait(false);
        if (primary.IoFailure)
        {
            // 主档“暂时读不了”不是缺档：禁止拿旧副本继续写，也不当作空名单允许覆盖。
            return new RollCallLoadResult(null, "无法读取主存档（暂时不可用）：" + primary.IoError) { Status = RollCallLoadStatus.Unavailable };
        }

        var recoveryReads = new List<CandidateRead>();
        for (var index = 1; index < dirs.Length; index++)
        {
            recoveryReads.Add(await ReadCandidateAsync(
                Path.Combine(dirs[index], RollCallDocumentFormat.FileName), RollCallCandidateSource.RecoveryCopy, cancellationToken).ConfigureAwait(false));
        }

        var unreadableRecovery = recoveryReads.FirstOrDefault(read => read.IoFailure);
        if (unreadableRecovery is not null)
        {
            // 无法验证旧副本是否更新时不自动选主档，避免它再次遮蔽较新的恢复副本。
            return new RollCallLoadResult(null, "无法读取旧恢复副本（暂时不可用），不能确认是否存在较新的名单：" + unreadableRecovery.IoError)
            {
                Status = RollCallLoadStatus.Unavailable,
            };
        }

        var valid = new List<RollCallRecoveryCandidate>();
        if (primary.Candidate is not null) valid.Add(primary.Candidate);
        foreach (var read in recoveryReads)
        {
            if (read.Candidate is not null) valid.Add(read.Candidate);
        }

        if (valid.Count == 0)
        {
            var problems = new List<string>();
            if (primary.Problem is not null) problems.Add("主存档无效：" + primary.Problem);
            for (var index = 1; index < dirs.Length; index++)
            {
                var read = recoveryReads[index - 1];
                if (read.Problem is not null) problems.Add("旧恢复副本无效：" + read.Problem);
            }
            if (problems.Count == 0) return RollCallLoadResult.Empty;
            return new RollCallLoadResult(null, "无法读取已保存的名单：" + string.Join("；", problems)) { Status = RollCallLoadStatus.Corrupt };
        }

        // 所有有效候选都验证完毕后再选：只有同一非空 ArchiveId 才能按最大 Revision 决定。
        RollCallRecoveryCandidate chosen;
        if (valid.Count == 1)
        {
            chosen = valid[0];
        }
        else if (valid.All(candidate => !candidate.IsLegacy
            && string.Equals(candidate.ArchiveId, valid[0].ArchiveId, StringComparison.Ordinal)))
        {
            var maxRevision = valid.Max(candidate => candidate.Revision);
            var newest = valid.Where(candidate => candidate.Revision == maxRevision).ToArray();
            if (newest.Length != 1)
            {
                return new RollCallLoadResult(null, "同一存档标识下存在修订号相同的多份副本，无法判定哪份更新，请选择要恢复的一份。")
                {
                    Status = RollCallLoadStatus.NeedsChoice,
                    Candidates = valid,
                };
            }
            chosen = newest[0];
        }
        else
        {
            return new RollCallLoadResult(null, "发现多份无法判定先后的名单存档（旧版存档或存档标识不同），请选择要恢复的一份。")
            {
                Status = RollCallLoadStatus.NeedsChoice,
                Candidates = valid,
            };
        }

        if (chosen.Source == RollCallCandidateSource.Primary)
        {
            return RollCallLoadResult.Loaded(chosen.Snapshot);
        }

        var primaryValid = primary.Candidate;
        string warning;
        if (primaryValid is not null)
        {
            warning = "主存档修订较旧（修订 " + primaryValid.Revision.ToString(CultureInfo.InvariantCulture)
                + "），已加载较新的恢复副本（修订 " + chosen.Revision.ToString(CultureInfo.InvariantCulture) + "）。请核对名单后继续。";
        }
        else if (primary.Problem is not null)
        {
            warning = "主存档损坏（" + primary.Problem + "），已加载旧恢复副本（"
                + (chosen.IsLegacy ? "旧版存档" : "修订 " + chosen.Revision.ToString(CultureInfo.InvariantCulture))
                + "）。原主档将在写回前另存保留，请核对名单后继续。";
        }
        else
        {
            warning = chosen.IsLegacy
                ? "主存档缺失，已从旧临时副本恢复（旧版存档）；请核对名单后继续。"
                : "主存档缺失，已从恢复副本加载修订 " + chosen.Revision.ToString(CultureInfo.InvariantCulture) + "；请核对名单后继续。";
        }

        return new RollCallLoadResult(chosen.Snapshot, warning)
        {
            Status = RollCallLoadStatus.Loaded,
            NeedsPrimaryRepair = true,
            PreservePrimaryBeforeSave = primary.Problem is not null,
        };
    }

    public async Task<RollCallSaveResult> SaveAsync(RollCallSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var invalid = RollCallDocumentValidator.ValidateForSave(snapshot);
        if (invalid is not null) return RollCallSaveResult.Failed(invalid);

        var dirs = directories();
        if (dirs.Length == 0) return RollCallSaveResult.Failed("没有可写的数据目录");
        var primaryDir = dirs[0];
        var target = Path.Combine(primaryDir, RollCallDocumentFormat.FileName);
        var temporary = Path.Combine(primaryDir,
            RollCallDocumentFormat.FileName + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var published = false;
        try
        {
            Directory.CreateDirectory(primaryDir);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, Options, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            // 关闭临时文件后读回校验，确认落盘内容可解析且就是这次修订，再原子替换。
            var verification = await ReadFileAsync(temporary, cancellationToken).ConfigureAwait(false);
            if (verification.State != ReadState.Content)
                return RollCallSaveResult.Failed("写入校验失败：无法读回临时存档");
            RollCallSnapshot? written;
            try
            {
                written = JsonSerializer.Deserialize<RollCallSnapshot>(verification.Text!, Options);
            }
            catch (JsonException)
            {
                return RollCallSaveResult.Failed("写入校验失败：临时存档不是有效 JSON");
            }
            var checkedWritten = RollCallDocumentValidator.ValidateAndMigrate(written);
            if (!checkedWritten.IsValid
                || !string.Equals(checkedWritten.Snapshot!.ArchiveId, snapshot.ArchiveId, StringComparison.Ordinal)
                || checkedWritten.Snapshot.Revision != snapshot.Revision
                || checkedWritten.Snapshot.Students.Count != snapshot.Students.Count
                || checkedWritten.Snapshot.Events.Count != snapshot.Events.Count)
            {
                return RollCallSaveResult.Failed("写入校验失败：临时存档内容与本次修订不一致");
            }

            File.Move(temporary, target, true);
            published = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return RollCallSaveResult.Failed(exception.Message);
        }
        finally
        {
            if (!published) TryDelete(temporary);
        }

        // 发布成功后再清理旧副本；清理失败只能作为警告，不能把已落盘的结果改成失败。
        var warning = await CleanupRecoveryCopiesAsync(snapshot, dirs).ConfigureAwait(false);
        TryDelete(Path.Combine(primaryDir, RollCallDocumentFormat.FileName + RollCallDocumentFormat.LockedTempSuffix));
        return RollCallSaveResult.Saved(warning);
    }

    public Task<string?> PreserveExistingFilesAsync(bool includeRecoveryCopies, CancellationToken cancellationToken = default)
    {
        var dirs = directories();
        var errors = new List<string>();
        var count = includeRecoveryCopies ? dirs.Length : Math.Min(1, dirs.Length);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = dirs[index];
            var path = Path.Combine(dir, RollCallDocumentFormat.FileName);
            try
            {
                if (!File.Exists(path)) continue;
                var backup = Path.Combine(dir, RollCallDocumentFormat.PreviousPrefix
                    + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + "-"
                    + Guid.NewGuid().ToString("N")[..8] + ".json");
                File.Move(path, backup);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception.Message);
            }
        }
        return Task.FromResult<string?>(errors.Count == 0 ? null : string.Join("；", errors));
    }

    private static async Task<CandidateRead> ReadCandidateAsync(string path, RollCallCandidateSource source, CancellationToken cancellationToken)
    {
        var read = await ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
        if (read.State == ReadState.Missing) return new CandidateRead(false, null, null, null);
        if (read.State == ReadState.Unavailable) return new CandidateRead(true, read.Error, null, null);
        try
        {
            var raw = JsonSerializer.Deserialize<RollCallSnapshot>(read.Text!, Options);
            var validation = RollCallDocumentValidator.ValidateAndMigrate(raw);
            if (!validation.IsValid) return new CandidateRead(false, null, null, validation.Problem);
            var snapshot = validation.Snapshot!;
            return new CandidateRead(false, null, new RollCallRecoveryCandidate(source, snapshot, snapshot.ArchiveId, snapshot.Revision, validation.IsLegacy), null);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return new CandidateRead(false, null, null, "JSON 格式无效");
        }
    }

    private static async Task<FileReadOutcome> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path))
            {
                // File.Exists 在无权限时也会返回 false：再用属性区分明确缺失与暂时不可访问。
                try
                {
                    _ = File.GetAttributes(path);
                }
                catch (FileNotFoundException)
                {
                    return new FileReadOutcome(ReadState.Missing, null, null);
                }
                catch (DirectoryNotFoundException)
                {
                    return new FileReadOutcome(ReadState.Missing, null, null);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return new FileReadOutcome(ReadState.Unavailable, null, exception.Message);
                }
            }
            var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return new FileReadOutcome(ReadState.Content, text, null);
        }
        catch (FileNotFoundException)
        {
            return new FileReadOutcome(ReadState.Missing, null, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new FileReadOutcome(ReadState.Missing, null, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new FileReadOutcome(ReadState.Unavailable, null, exception.Message);
        }
    }

    private static async Task<string?> CleanupRecoveryCopiesAsync(RollCallSnapshot saved, string[] dirs)
    {
        var warnings = new List<string>();
        for (var index = 1; index < dirs.Length; index++)
        {
            var dir = dirs[index];
            var path = Path.Combine(dir, RollCallDocumentFormat.FileName);
            try
            {
                var read = await ReadFileAsync(path, CancellationToken.None).ConfigureAwait(false);
                if (read.State == ReadState.Missing) continue;
                if (read.State != ReadState.Content)
                {
                    warnings.Add("旧恢复副本暂时无法读取，未清理");
                    continue;
                }
                RollCallSnapshot? raw;
                try
                {
                    raw = JsonSerializer.Deserialize<RollCallSnapshot>(read.Text!, Options);
                }
                catch (JsonException)
                {
                    continue; // 无法解析的旧副本可能仍可人工抢救，不删除。
                }
                var validation = RollCallDocumentValidator.ValidateAndMigrate(raw);
                if (!validation.IsValid) continue;
                var candidate = validation.Snapshot!;
                var sameArchive = !validation.IsLegacy && string.Equals(candidate.ArchiveId, saved.ArchiveId, StringComparison.Ordinal);
                if (sameArchive && candidate.Revision <= saved.Revision)
                {
                    File.Delete(path);
                }
                else
                {
                    // 不同存档谱系/旧版来源不明：不删除也不自动采用，移出活动文件名供人工核对。
                    var unselected = Path.Combine(dir, RollCallDocumentFormat.UnselectedPrefix
                        + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + "-"
                        + Guid.NewGuid().ToString("N")[..8] + ".json");
                    File.Move(path, unselected);
                    warnings.Add("旧恢复副本与当前存档不属于同一修订谱系，已另存为 " + Path.GetFileName(unselected) + "，未自动采用。");
                }
                TryDelete(Path.Combine(dir, RollCallDocumentFormat.FileName + RollCallDocumentFormat.LockedTempSuffix));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                warnings.Add("清理旧恢复副本失败：" + exception.Message);
            }
        }
        return warnings.Count == 0 ? null : string.Join("；", warnings);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal static class RollCallStore
{
    private const string PackageDataName = "exusiai.roll-call";
    internal static IRollCallStore Default { get; } = new FileRollCallStore();

    /// <summary>首个目录是唯一允许自动写入的用户私有持久目录；其余仅作旧版遗留副本的只读恢复来源。</summary>
    internal static string[] Directories => ResolveDirectories(
        Environment.GetEnvironmentVariable("EXUSIAI_DATA_ROOT"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.GetTempPath());

    internal static string[] ResolveDirectories(string? dataRootOverride, string? localApplicationData, string? tempDirectory)
    {
        if (!string.IsNullOrWhiteSpace(dataRootOverride))
        {
            var root = Path.GetFullPath(dataRootOverride);
            return new[]
            {
                Path.Combine(root, "plugin-data", PackageDataName),
                Path.Combine(root, "temp", PackageDataName)
            };
        }

        var local = string.IsNullOrWhiteSpace(localApplicationData)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localApplicationData;
        var temp = string.IsNullOrWhiteSpace(tempDirectory) ? Path.GetTempPath() : tempDirectory;
        return new[]
        {
            Path.Combine(local, "ExusiAI", "plugin-data", PackageDataName),
            Path.Combine(temp, "ExusiAI", PackageDataName)
        };
    }

    public static async Task<RollCallSnapshot?> LoadAsync()
    {
        var result = await Default.LoadAsync().ConfigureAwait(false);
        return result.Snapshot;
    }

    public static async Task<bool> TrySaveAsync(RollCallSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.SchemaVersion != RollCallDocumentFormat.CurrentSchemaVersion
            || string.IsNullOrWhiteSpace(snapshot.ArchiveId)
            || snapshot.Revision <= 0)
        {
            // 兼容旧调用：裸快照视为一次新存档写入（旧数据先经过会话构造/校验规整）。
            var normalized = new RollCallSession(snapshot).Snapshot() with
            {
                SchemaVersion = RollCallDocumentFormat.CurrentSchemaVersion,
                ArchiveId = string.IsNullOrWhiteSpace(snapshot.ArchiveId) ? Guid.NewGuid().ToString("N") : snapshot.ArchiveId,
                Revision = snapshot.Revision > 0 ? snapshot.Revision : 1,
            };
            snapshot = normalized;
        }
        var result = await Default.SaveAsync(snapshot).ConfigureAwait(false);
        return result.Success;
    }
}
