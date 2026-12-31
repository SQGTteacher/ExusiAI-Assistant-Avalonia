using System.Collections.Immutable;
using ExusiAI.Extension.Abstractions;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Extension.Runtime;

public sealed record ExtensionRuntimeEntry(
    DiscoveredPackage Package,
    PackageState State,
    IExusiAIPlugin? Instance,
    string? FailureCode,
    string? FailureMessage);

public sealed class ExtensionStopBlockedException : InvalidOperationException
{
    public ExtensionStopPreparationResult Result { get; }

    public ExtensionStopBlockedException(ExtensionStopPreparationResult result)
        : base(string.IsNullOrWhiteSpace(result.Message) ? "插件尚未完成安全保存，不能停止或重启。" : result.Message)
    {
        Result = result;
    }
}

public sealed class ExtensionRuntime : IAsyncDisposable
{
    private readonly PackageDiscoveryService discovery;
    private readonly ILogger<ExtensionRuntime> logger;
    private readonly ExtensionRuntimeOptions options;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<RuntimeSlot> slots = [];
    private readonly Dictionary<RuntimeSlot, Task<ExtensionStopPreparationResult>> pendingStopPreparations = new();
    private long stopPreparationSequence;
    private bool disposed;

    public ExtensionRuntime(PackageDiscoveryService discovery, ILogger<ExtensionRuntime> logger)
        : this(discovery, logger, null)
    {
    }

    public ExtensionRuntime(PackageDiscoveryService discovery, ILogger<ExtensionRuntime> logger, ExtensionRuntimeOptions? options)
    {
        this.discovery = discovery;
        this.logger = logger;
        this.options = options ?? ExtensionRuntimeOptions.Default;
    }

    public IReadOnlyList<ExtensionRuntimeEntry> Entries => slots.Select(x => x.Snapshot).ToImmutableArray();
    public ImmutableArray<PackageDiscoveryFailure> DiscoveryFailures { get; private set; } = [];
    public event EventHandler? EntriesChanged;

    public Task DiscoverAsync(string packagesRoot, CancellationToken cancellationToken = default) =>
        DiscoverAsync([packagesRoot], cancellationToken);

    public Task DiscoverAsync(IEnumerable<string> packageRoots, CancellationToken cancellationToken = default) =>
        DiscoverCoreAsync(packageRoots, packageFilter: null, cancellationToken);

    /// <summary>按宿主的只读隔离策略筛选候选；被排除的包不创建槽位，也不会进入启动阶段。</summary>
    public Task DiscoverAsync(IEnumerable<string> packageRoots, Func<DiscoveredPackage, bool> packageFilter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packageFilter);
        return DiscoverCoreAsync(packageRoots, packageFilter, cancellationToken);
    }

    private async Task DiscoverCoreAsync(IEnumerable<string> packageRoots, Func<DiscoveredPackage, bool>? packageFilter,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(packageRoots);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slots.Any(x => x.SuspendedInstance is not null ||
                x.Snapshot.State is PackageState.Loaded or PackageState.Initialized or PackageState.Running))
                throw new InvalidOperationException("Stop loaded extensions before running discovery again.");

            var packages = new List<DiscoveredPackage>();
            var failures = ImmutableArray.CreateBuilder<PackageDiscoveryFailure>();
            var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in packageRoots.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var result = await discovery.DiscoverAsync(root, cancellationToken).ConfigureAwait(false);
                failures.AddRange(result.Failures);
                foreach (var package in result.Packages)
                {
                    if (packageFilter is not null && !packageFilter(package)) continue;
                    if (packageIds.Add(package.Manifest.Id)) packages.Add(package);
                    else failures.Add(new(package.RootPath, "duplicate-id", $"Package id '{package.Manifest.Id}' was already discovered in another package root."));
                }
            }
            slots.Clear();
            slots.AddRange(packages.Select(x => new RuntimeSlot(new(x, PackageState.Validated, null, null, null))));
            DiscoveryFailures = failures.ToImmutable();
            EntriesChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { gate.Release(); }
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => StartAsync([], cancellationToken);

    public async Task StartAsync(IEnumerable<string> disabledPackageIds, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(disabledPackageIds);
        var disabled = disabledPackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var index = 0; index < slots.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slot = slots[index];
                if (slot.Snapshot.Package.Manifest.Type != PackageType.Plugin || slot.Snapshot.State != PackageState.Validated) continue;
                if (disabled.Contains(slot.Snapshot.Package.Manifest.Id))
                {
                    slot.Snapshot = slot.Snapshot with { State = PackageState.Disabled };
                    EntriesChanged?.Invoke(this, EventArgs.Empty);
                    continue;
                }
                await TryStartOneAsync(slot, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    public async Task SetEnabledAsync(string packageId, bool enabled, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var slot = slots.FirstOrDefault(x => string.Equals(x.Snapshot.Package.Manifest.Id, packageId, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Extension '{packageId}' was not discovered.");
            if (slot.Snapshot.Package.Manifest.Type != PackageType.Plugin)
                throw new InvalidOperationException("Only plugin packages can be enabled or disabled.");

            if (enabled)
            {
                if (slot.Snapshot.State == PackageState.Running) return;
                slot.Snapshot = slot.Snapshot with { State = PackageState.Validated, FailureCode = null, FailureMessage = null };
                EntriesChanged?.Invoke(this, EventArgs.Empty);
                await TryStartOneAsync(slot, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (slot.Snapshot.State == PackageState.Disabled && slot.SuspendedInstance is null) return;
                var preparation = await PrepareSlotsForStopAsync([slot], ExtensionStopReason.Disable, cancellationToken).ConfigureAwait(false);
                if (!preparation.IsDurable)
                {
                    throw new ExtensionStopBlockedException(preparation);
                }
                try
                {
                    await StopOneAsync(slot, PackageState.Disabled, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 准备已成功，但后续停用被取消；插件实例仍存活并恢复运行，必须撤销本轮冻结。
                    CancelPreparedSurvivorsHeldGate(preparation, [slot]);
                    throw;
                }
            }
        }
        finally { gate.Release(); }
    }

    public async Task<DiscoveredPackage> RemoveAsync(string packageId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var slot = slots.FirstOrDefault(x => string.Equals(x.Snapshot.Package.Manifest.Id, packageId, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Extension '{packageId}' was not discovered.");
            if (slot.Snapshot.State != PackageState.Disabled || slot.SuspendedInstance is not null)
            {
                var preparation = await PrepareSlotsForStopAsync([slot], ExtensionStopReason.Uninstall, cancellationToken).ConfigureAwait(false);
                if (!preparation.IsDurable)
                {
                    throw new ExtensionStopBlockedException(preparation);
                }
                try
                {
                    await StopOneAsync(slot, PackageState.Stopped, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 卸载停止被取消时实例未离开运行时；撤销冻结，不能把仍标记运行的插件留在已准备态。
                    CancelPreparedSurvivorsHeldGate(preparation, [slot]);
                    throw;
                }
            }
            slots.Remove(slot);
            EntriesChanged?.Invoke(this, EventArgs.Empty);
            return slot.Snapshot.Package;
        }
        finally { gate.Release(); }
    }

    public async Task AddAndStartAsync(DiscoveredPackage package, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(package);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slots.Any(x => string.Equals(x.Snapshot.Package.Manifest.Id, package.Manifest.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Extension '{package.Manifest.Id}' is already installed.");
            var slot = new RuntimeSlot(new(package, PackageState.Validated, null, null, null));
            slots.Add(slot);
            EntriesChanged?.Invoke(this, EventArgs.Empty);
            if (package.Manifest.Type == PackageType.Plugin)
            {
                await TryStartOneAsync(slot, cancellationToken).ConfigureAwait(false);
                if (slot.Snapshot.State == PackageState.Failed)
                {
                    slots.Remove(slot);
                    EntriesChanged?.Invoke(this, EventArgs.Empty);
                    throw new InvalidOperationException(slot.Snapshot.FailureMessage ?? "The plugin could not be started.");
                }
            }
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 任何停机入口都不能绕过保存屏障：先让参与者冻结并确认落盘，再允许 Stop/Dispose 清理。
            var preparation = await PrepareSlotsForStopAsync(slots.AsEnumerable().Reverse().ToArray(), ExtensionStopReason.Exit, cancellationToken).ConfigureAwait(false);
            if (!preparation.IsDurable) throw new ExtensionStopBlockedException(preparation);
            for (var index = slots.Count - 1; index >= 0; index--)
            {
                var slot = slots[index];
                if (slot.Snapshot.State == PackageState.Disabled && slot.SuspendedInstance is null) continue;
                try
                {
                    await StopOneAsync(slot, PackageState.Stopped, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 当前槽位恢复运行，尚未轮到的槽位仍存活；只撤销这些幸存者，已成功停止的实例不再触碰。
                    CancelPreparedSurvivorsHeldGate(preparation, slots.Take(index + 1).ToArray());
                    throw;
                }
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// 停机/重启的可撤销准备阶段：逐个调用可选插件屏障，只有所有参与者均已确认持久化或无改动才返回成功。
    /// 任一失败或超时会取消已冻结的参与者；返回后调用方仍可恢复编辑，但不得摘页或提交候选。
    /// </summary>
    public async Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PrepareSlotsForStopAsync(slots.AsEnumerable().Reverse().ToArray(), reason, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task CancelPreparedRoundAsync(long generation,
        IReadOnlyList<(IExtensionStopPreparation Participant, RuntimeSlot Slot)> participants)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { CancelPreparedRoundHeldGate(generation, participants, null); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// 调用方必须已持有 gate。旧代次完全无操作；即使代次相同也只取消本轮实际登记且仍为原实例的参与者。
    /// survivingSlots 为 null 表示整轮取消；内部停止入口只用它撤销取消后仍存活的槽位，不触碰已成功停止者。
    /// </summary>
    private void CancelPreparedRoundHeldGate(long generation,
        IReadOnlyList<(IExtensionStopPreparation Participant, RuntimeSlot Slot)> participants,
        IReadOnlyCollection<RuntimeSlot>? survivingSlots)
    {
        if (generation != stopPreparationSequence) return;
        foreach (var item in participants.Reverse())
        {
            if (survivingSlots is not null && !survivingSlots.Contains(item.Slot)) continue;
            if (Participant(item.Slot) is { } current && ReferenceEquals(current, item.Participant))
                TryCancelStopPreparation(current, item.Slot);
        }
    }

    private sealed class StopPreparationLease : IExtensionStopPreparationLease
    {
        private readonly ExtensionRuntime owner;
        private readonly long generation;
        private readonly (IExtensionStopPreparation Participant, RuntimeSlot Slot)[] participants;
        private int consumed;

        internal StopPreparationLease(ExtensionRuntime owner, long generation,
            IReadOnlyList<(IExtensionStopPreparation Participant, RuntimeSlot Slot)> participants)
        {
            this.owner = owner;
            this.generation = generation;
            this.participants = participants.ToArray();
        }

        public async Task CancelAsync()
        {
            if (Interlocked.Exchange(ref consumed, 1) != 0) return;
            await owner.CancelPreparedRoundAsync(generation, participants).ConfigureAwait(false);
        }

        /// <summary>仅供已持有 runtime gate 的内部停止入口在取消后撤销幸存实例；同样一次性。</summary>
        internal void CancelSurvivorsHeldGate(IReadOnlyCollection<RuntimeSlot> survivingSlots)
        {
            if (Interlocked.Exchange(ref consumed, 1) != 0) return;
            owner.CancelPreparedRoundHeldGate(generation, participants, survivingSlots);
        }
    }

    private static void ReleasePreparationCancellationWhenCompleted(Task preparation, CancellationTokenSource participantCancellation)
    {
        // 成功/故障/取消都释放；父令牌已取消后，插件迟到使用链接令牌仍有有效WaitHandle，直到它自己的Task结束。
        _ = preparation.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), participantCancellation,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void CancelPreparedSurvivorsHeldGate(ExtensionStopPreparationResult preparation,
        IReadOnlyCollection<RuntimeSlot> survivingSlots)
    {
        if (preparation.Lease is StopPreparationLease lease)
            lease.CancelSurvivorsHeldGate(survivingSlots);
    }

    private static IExtensionStopPreparation? Participant(RuntimeSlot slot) =>
        slot.Snapshot.Instance as IExtensionStopPreparation
        ?? slot.SuspendedInstance as IExtensionStopPreparation;

    private void TryCancelStopPreparation(IExtensionStopPreparation participant, RuntimeSlot slot)
    {
        try { participant.CancelStopPreparation(); }
        catch (Exception exception)
        {
            logger.LogWarning("Extension {PackageId} failed to cancel stop preparation ({ExceptionType}).",
                slot.Snapshot.Package.Manifest.Id, exception.GetType().Name);
        }
    }

    private async Task<ExtensionStopPreparationResult> PrepareSlotsForStopAsync(IReadOnlyList<RuntimeSlot> targets,
        ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        // 每次准备拥有独立编号；仍挂起的旧准备先等待其真正收尾，不能与下一轮写盘并发。
        var generation = ++stopPreparationSequence;
        var prepared = new List<(IExtensionStopPreparation Participant, RuntimeSlot Slot)>();
        var anyChanged = false;
        foreach (var slot in targets)
        {
            if (Participant(slot) is not { } participant) continue;

            if (pendingStopPreparations.TryGetValue(slot, out var previous) && previous is { IsCompleted: false })
            {
                try
                {
                    // 上一轮可能已超时/被取消并作废；这里只等它退出，绝不采信它迟到的冻结结果。
                    await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    foreach (var item in prepared.AsEnumerable().Reverse()) TryCancelStopPreparation(item.Participant, item.Slot);
                    return ExtensionStopPreparationResult.TimedOut("等待上一轮插件准备收尾超过预算或已取消，应用保持运行，可重试。");
                }
                catch (Exception exception)
                {
                    logger.LogWarning("Extension {PackageId} previous stop preparation ended with {ExceptionType}; continuing with a new preparation.",
                        slot.Snapshot.Package.Manifest.Id, exception.GetType().Name);
                }
                if (generation != stopPreparationSequence || cancellationToken.IsCancellationRequested)
                {
                    foreach (var item in prepared.AsEnumerable().Reverse()) TryCancelStopPreparation(item.Participant, item.Slot);
                    return ExtensionStopPreparationResult.TimedOut("插件准备代次已变化或已取消，应用保持运行，可重试。");
                }
            }

            Task<ExtensionStopPreparationResult>? pending = null;
            ExtensionStopPreparationResult result;
            try
            {
                // r70：宿主预算可能在插件Task仍运行时返回并释放自己的CTS；给本轮参与者独立链接令牌，寿命绑定真实Task。
                var participantCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task<ExtensionStopPreparationResult> preparedTask;
                try
                {
                    preparedTask = participant.PrepareForStopAsync(reason, participantCancellation.Token);
                }
                catch
                {
                    participantCancellation.Dispose();
                    throw;
                }
                pending = preparedTask;
                if (preparedTask is null)
                {
                    participantCancellation.Dispose();
                    throw new InvalidOperationException("插件未返回可等待的停止准备任务。");
                }
                ReleasePreparationCancellationWhenCompleted(preparedTask, participantCancellation);
                pendingStopPreparations[slot] = preparedTask;
                result = await preparedTask.WaitAsync(cancellationToken).ConfigureAwait(false)
                    ?? ExtensionStopPreparationResult.Failed("插件未返回保存结果。");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (pending is { IsCompleted: false })
                {
                    _ = pending.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                // 取消只作用于本轮已登记参与者；参与者按自己的准备编号拒绝迟到结果，运行时保留 pending 供下一轮等待。
                TryCancelStopPreparation(participant, slot);
                foreach (var item in prepared.AsEnumerable().Reverse()) TryCancelStopPreparation(item.Participant, item.Slot);
                return ExtensionStopPreparationResult.TimedOut("插件保存超过准备预算或已取消，应用保持运行，可重试。");
            }
            catch (Exception exception)
            {
                logger.LogWarning("Extension {PackageId} stop preparation failed ({ExceptionType}).",
                    slot.Snapshot.Package.Manifest.Id, exception.GetType().Name);
                result = ExtensionStopPreparationResult.Failed("插件保存异常，应用保持运行，可重试。");
            }

            if (generation != stopPreparationSequence)
            {
                // 理论上 gate 串行下不会发生；若未来允许并发布景，旧代次结果一律作废且不得解除新冻结。
                return ExtensionStopPreparationResult.Failed("插件准备代次已变化，本次结果作废。");
            }

            if (!result.IsDurable)
            {
                // 失败/超时但底层写入任务可能仍未返回：先作废本次代次，随后它完成后不得覆盖新状态。
                TryCancelStopPreparation(participant, slot);
                foreach (var item in prepared.AsEnumerable().Reverse()) TryCancelStopPreparation(item.Participant, item.Slot);
                return result.Status is ExtensionStopPreparationStatus.TimedOut ? result :
                    new ExtensionStopPreparationResult(result.Status,
                        string.IsNullOrWhiteSpace(result.Message) ? "插件尚未完成安全保存，应用保持运行。" : result.Message,
                        result.Retryable);
            }
            if (pending is { IsCompleted: true }) pendingStopPreparations.Remove(slot);
            if (!string.IsNullOrWhiteSpace(result.Message)) logger.LogWarning("Extension {PackageId} stop preparation: {Message}", slot.Snapshot.Package.Manifest.Id, result.Message);
            prepared.Add((participant, slot));
            anyChanged |= result.Status == ExtensionStopPreparationStatus.Persisted;
        }
        var lease = prepared.Count == 0 ? null : new StopPreparationLease(this, generation, prepared);
        return (anyChanged ? ExtensionStopPreparationResult.Persisted : ExtensionStopPreparationResult.NoChanges) with { Lease = lease };
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        disposed = true;
        gate.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task StartOneAsync(RuntimeSlot slot, CancellationToken cancellationToken)
    {
        if (slot.SuspendedInstance is { } suspended)
        {
            slot.SuspendedInstance = null;
            slot.Snapshot = slot.Snapshot with { State = PackageState.Initialized, Instance = suspended };
            EntriesChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                await ((ISuspendablePlugin)suspended).ResumeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                slot.SuspendedInstance = suspended;
                slot.Snapshot = slot.Snapshot with { State = PackageState.Disabled, Instance = null };
                EntriesChanged?.Invoke(this, EventArgs.Empty);
                throw;
            }
            slot.Snapshot = slot.Snapshot with { State = PackageState.Running };
            EntriesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var package = slot.Snapshot.Package;
        logger.LogInformation("Extension {PackageId} loading from {RootPath}.", package.Manifest.Id, package.RootPath);
        var entryPoint = package.Manifest.EntryPoint ?? throw new InvalidOperationException("A plugin entry point is required.");
        if (!PackagePathResolver.TryResolve(package.RootPath, entryPoint.Assembly, out var assemblyPath) || !File.Exists(assemblyPath))
            throw new FileNotFoundException("The plugin assembly does not exist inside its package.", entryPoint.Assembly);

        // 加载前先判平台：WPF 插件在 Avalonia 宿主里根本不该被加载，
        // 抛"不兼容"比让它加载到一半再炸更干净，也不会留下半初始化的 ALC。
        if (PackagePlatformInspector.Detect(assemblyPath) == PackagePlatform.Wpf)
        {
            throw new IncompatibleHostException("该插件面向 WPF 宿主，Avalonia 宿主不会加载它。");
        }

        slot.LoadContext = new(assemblyPath, options.SharedAssemblies);
        var assembly = slot.LoadContext.LoadMainAssembly();
        var type = assembly.GetType(entryPoint.Type, throwOnError: true, ignoreCase: false)
            ?? throw new TypeLoadException($"Entry point '{entryPoint.Type}' was not found.");
        if (type.IsAbstract || !typeof(IExusiAIPlugin).IsAssignableFrom(type))
            throw new InvalidOperationException("The entry point must be a concrete IExusiAIPlugin implementation.");

        var plugin = Activator.CreateInstance(type) as IExusiAIPlugin
            ?? throw new InvalidOperationException("The entry point requires a public parameterless constructor.");
        slot.Snapshot = slot.Snapshot with { State = PackageState.Loaded, Instance = plugin };
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        await plugin.InitializeAsync(new ExtensionContext(package.Manifest.Id, new ExtensionLogger(logger, package.Manifest.Id), package.RootPath), cancellationToken).ConfigureAwait(false);
        slot.Snapshot = slot.Snapshot with { State = PackageState.Initialized };
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        await plugin.StartAsync(cancellationToken).ConfigureAwait(false);
        slot.Snapshot = slot.Snapshot with { State = PackageState.Running };
        logger.LogInformation("Extension {PackageId} started.", package.Manifest.Id);
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task TryStartOneAsync(RuntimeSlot slot, CancellationToken cancellationToken)
    {
        try
        {
            await StartOneAsync(slot, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (IsIncompatibleHostFailure(exception))
        {
            logger.LogInformation("Extension {PackageId} targets the WPF host and is skipped: {Message}",
                slot.Snapshot.Package.Manifest.Id, exception.Message);
            await CleanupFailedSlotAsync(slot).ConfigureAwait(false);
            slot.Snapshot = slot.Snapshot with
            {
                State = PackageState.Disabled,
                Instance = null,
                FailureCode = "incompatible-host",
                FailureMessage = "该插件面向 WPF 宿主，Avalonia 宿主不会加载它。"
            };
            EntriesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Extension {PackageId} failed during startup.", slot.Snapshot.Package.Manifest.Id);
            await CleanupFailedSlotAsync(slot).ConfigureAwait(false);
            slot.Snapshot = slot.Snapshot with
            {
                State = PackageState.Failed,
                Instance = null,
                FailureCode = "plugin-start-failed",
                FailureMessage = exception.Message
            };
            EntriesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>加载前由 <see cref="PackagePlatformInspector"/> 判定的 WPF 插件走这里，按“不兼容”跳过。</summary>
    private static bool IsIncompatibleHostFailure(Exception exception) =>
        exception is IncompatibleHostException;

    private async Task StopOneAsync(RuntimeSlot slot, PackageState finalState, CancellationToken cancellationToken)
    {
        var instance = slot.Snapshot.Instance;
        logger.LogInformation(
            "Extension {PackageId} stopping (state: {State}, instance: {HasInstance}, suspended: {HasSuspended}).",
            slot.Snapshot.Package.Manifest.Id,
            slot.Snapshot.State,
            instance is not null,
            slot.SuspendedInstance is not null);
        if (instance is null)
        {
            if (slot.SuspendedInstance is { } suspended)
            {
                slot.Snapshot = slot.Snapshot with { State = PackageState.Stopping };
                EntriesChanged?.Invoke(this, EventArgs.Empty);
                var unload = false;
                try
                {
                    await suspended.StopAsync(cancellationToken).ConfigureAwait(false);
                    await DisposeInstanceAsync(suspended).ConfigureAwait(false);
                    slot.SuspendedInstance = null;
                    slot.Snapshot = slot.Snapshot with
                    {
                        State = finalState,
                        Instance = null,
                        FailureCode = null,
                        FailureMessage = null
                    };
                    unload = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    slot.Snapshot = slot.Snapshot with { State = PackageState.Disabled, Instance = null };
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Extension {PackageId} failed during shutdown.", slot.Snapshot.Package.Manifest.Id);
                    await CleanupInstanceAsync(suspended).ConfigureAwait(false);
                    slot.SuspendedInstance = null;
                    slot.Snapshot = slot.Snapshot with
                    {
                        State = PackageState.Failed,
                        Instance = null,
                        FailureCode = "plugin-stop-failed",
                        FailureMessage = exception.Message
                    };
                    unload = true;
                }
                finally
                {
                    if (unload)
                    {
                        slot.LoadContext?.Unload();
                        slot.LoadContext = null;
                    }
                    EntriesChanged?.Invoke(this, EventArgs.Empty);
                }
                return;
            }

            slot.Snapshot = slot.Snapshot with { State = finalState, FailureCode = null, FailureMessage = null };
            EntriesChanged?.Invoke(this, EventArgs.Empty);
            slot.LoadContext?.Unload();
            slot.LoadContext = null;
            return;
        }

        slot.Snapshot = slot.Snapshot with { State = PackageState.Stopping };
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        var suspend = finalState == PackageState.Disabled && instance is ISuspendablePlugin;
        var unloadContext = false;
        try
        {
            if (suspend)
            {
                await ((ISuspendablePlugin)instance).SuspendAsync(cancellationToken).ConfigureAwait(false);
                slot.SuspendedInstance = instance;
            }
            else
            {
                await instance.StopAsync(cancellationToken).ConfigureAwait(false);
                await DisposeInstanceAsync(instance).ConfigureAwait(false);
                unloadContext = true;
            }
            slot.Snapshot = slot.Snapshot with
            {
                State = finalState,
                Instance = null,
                FailureCode = null,
                FailureMessage = null
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            slot.Snapshot = slot.Snapshot with { State = PackageState.Running, Instance = instance };
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Extension {PackageId} failed during shutdown.", slot.Snapshot.Package.Manifest.Id);
            await CleanupInstanceAsync(instance).ConfigureAwait(false);
            slot.SuspendedInstance = null;
            unloadContext = true;
            slot.Snapshot = slot.Snapshot with { State = PackageState.Failed, Instance = null, FailureCode = "plugin-stop-failed", FailureMessage = exception.Message };
        }
        finally
        {
            if (unloadContext)
            {
                slot.LoadContext?.Unload();
                slot.LoadContext = null;
            }
            EntriesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static async Task CleanupFailedSlotAsync(RuntimeSlot slot)
    {
        if (slot.Snapshot.Instance is not null)
        {
            await CleanupInstanceAsync(slot.Snapshot.Instance).ConfigureAwait(false);
        }
        else if (slot.SuspendedInstance is { } suspended)
        {
            await CleanupInstanceAsync(suspended).ConfigureAwait(false);
        }
        slot.SuspendedInstance = null;
        slot.LoadContext?.Unload();
        slot.LoadContext = null;
    }

    private static async ValueTask DisposeInstanceAsync(IExusiAIPlugin plugin)
    {
        if (plugin is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else if (plugin is IDisposable disposable) disposable.Dispose();
    }

    private static async Task CleanupInstanceAsync(IExusiAIPlugin plugin)
    {
        try { await plugin.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        try { await DisposeInstanceAsync(plugin).ConfigureAwait(false); } catch { }
    }

    private sealed class RuntimeSlot(ExtensionRuntimeEntry snapshot)
    {
        public ExtensionRuntimeEntry Snapshot { get; set; } = snapshot;
        public PackageLoadContext? LoadContext { get; set; }
        public IExusiAIPlugin? SuspendedInstance { get; set; }
    }

    private sealed record ExtensionContext(string PackageId, IExtensionLogger Logger, string PackageDirectory) : IExtensionPackageContext;

    private sealed class ExtensionLogger(ILogger logger, string packageId) : IExtensionLogger
    {
        public void Information(string message) => logger.LogInformation("[{PackageId}] {Message}", packageId, message);
        public void Warning(string message) => logger.LogWarning("[{PackageId}] {Message}", packageId, message);
        public void Error(string message, Exception? exception = null) => logger.LogError(exception, "[{PackageId}] {Message}", packageId, message);
    }
}
