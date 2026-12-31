using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.RollCall;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class RollCallCoordinatorTests
{
    [Fact]
    public async Task LoadingNewerRecoveryCopyRepairsPrimaryAtNextRevision()
    {
        var store = new FakeStore
        {
            LoadResult = new RollCallLoadResult(
                RollCallTestData.Document([new("甲"), new("乙")], "archive-a", 2),
                "主存档缺失，已从恢复副本加载修订 2；请核对名单后继续。")
            {
                Status = RollCallLoadStatus.Loaded,
                NeedsPrimaryRepair = true,
            },
        };
        var coordinator = new RollCallCoordinator(store);

        var loaded = await coordinator.EnsureLoadedAsync();

        Assert.Single(store.Attempts);
        Assert.Equal(3, store.Attempts[0].Revision);
        Assert.Equal("archive-a", store.Attempts[0].ArchiveId);
        Assert.Equal(3, coordinator.PersistedRevision);
        Assert.Equal(3, coordinator.CurrentRevision);
        Assert.False(coordinator.HasUnsavedChanges);
        Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
        Assert.Contains("已写回主存档", loaded.Warning);
    }

    [Fact]
    public async Task RepairFailureKeepsDirtyStateAndRetrySavesSameRevision()
    {
        var store = new FakeStore
        {
            LoadResult = new RollCallLoadResult(RollCallTestData.Document([new("甲")], "archive-a", 2), "恢复副本尚未写回。")
            {
                Status = RollCallLoadStatus.Loaded,
                NeedsPrimaryRepair = true,
            },
            SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Failed("磁盘只读")),
        };
        var coordinator = new RollCallCoordinator(store);

        await coordinator.EnsureLoadedAsync();

        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.Equal(3, coordinator.CurrentRevision);
        Assert.True(coordinator.HasUnsavedChanges);
        Assert.True(coordinator.IsEditable);
        Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
        Assert.Contains("仅本次会话", coordinator.LoadResult.Warning);

        store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Saved());
        var retry = await coordinator.RetrySaveAsync();

        Assert.Equal(RollCallOperationOutcome.Applied, retry.Outcome);
        Assert.Equal(2, store.Attempts.Count);
        Assert.Equal(3, store.Attempts[1].Revision);
        Assert.Equal(3, coordinator.PersistedRevision);
        Assert.Equal(3, coordinator.CurrentRevision);
        Assert.False(coordinator.HasUnsavedChanges);
    }

    [Fact]
    public async Task ConcurrentMutationsSerializeThroughOneWriteQueueInRevisionOrder()
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("甲", "01"), new("乙", "02")], "archive-a", 1)),
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.SaveHandler = async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return await gate.Task;
            }
            return RollCallSaveResult.Saved();
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();

        var draw = coordinator.DrawAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RollCallStatus.Called, coordinator.Session.Current!.Status);
        var absent = coordinator.MarkAbsentAsync();
        await Task.Delay(50);

        Assert.False(absent.IsCompleted);
        Assert.Single(store.Attempts);
        Assert.Equal(2, store.Attempts[0].Revision);
        Assert.Equal(RollCallStatus.Called, coordinator.Session.Current!.Status);

        gate.SetResult(RollCallSaveResult.Saved());
        var drawResult = await draw;
        var absentResult = await absent;

        Assert.Equal(RollCallOperationOutcome.Applied, drawResult.Outcome);
        Assert.Equal(RollCallOperationOutcome.Applied, absentResult.Outcome);
        Assert.Equal([2L, 3L], store.Attempts.Select(item => item.Revision).ToArray());
        Assert.Equal(3, coordinator.PersistedRevision);
        Assert.Equal(RollCallStatus.Absent, coordinator.Session.Current!.Status);
        Assert.False(coordinator.HasUnsavedChanges);
    }

    [Fact]
    public async Task ReplaceRosterSwitchesOnlyAfterSaveAndKeepsOldRosterOnFailure()
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("旧甲", "01"), new("旧乙", "02")], "archive-a", 1)),
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveHandler = async (_, _) =>
        {
            entered.TrySetResult();
            return await gate.Task;
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();

        var replacing = coordinator.ReplaceRosterAsync([new("新甲"), new("新乙"), new("新丙")]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["旧甲", "旧乙"], coordinator.Session.Students.Select(student => student.Name).ToArray());
        gate.SetResult(RollCallSaveResult.Saved());
        var replaced = await replacing;

        Assert.True(replaced.Replaced, replaced.Error);
        Assert.Equal(["新甲", "新乙", "新丙"], coordinator.Session.Students.Select(student => student.Name).ToArray());
        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.Equal("archive-a", coordinator.ArchiveId);
        Assert.Empty(coordinator.Session.Events);
        Assert.False(coordinator.HasUnsavedChanges);

        store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Failed("不可写"));
        var failed = await coordinator.ReplaceRosterAsync([new("不应覆盖")]);

        Assert.False(failed.Replaced);
        Assert.Equal("不可写", failed.Error);
        Assert.Equal(["新甲", "新乙", "新丙"], coordinator.Session.Students.Select(student => student.Name).ToArray());
        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.False(coordinator.HasUnsavedChanges);
    }

    [Fact]
    public async Task StopPreparationFreezesWaitsForInFlightSaveAndNeverWritesTwice()
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("甲", "01"), new("乙", "02")], "archive-a", 1)),
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.SaveHandler = async (_, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            return await gate.Task;
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();
        var draw = coordinator.DrawAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coordinator.HasUnsavedChanges);

        var preparation = coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);
        Assert.True(coordinator.IsFrozen);
        Assert.False(coordinator.IsEditable);
        await Task.Delay(50);
        Assert.False(preparation.IsCompleted);

        gate.SetResult(RollCallSaveResult.Saved());
        var drawResult = await draw;
        var prepared = await preparation;

        Assert.Equal(RollCallOperationOutcome.Applied, drawResult.Outcome);
        Assert.Equal(ExtensionStopPreparationStatus.Persisted, prepared.Status);
        Assert.True(prepared.IsDurable);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.False(coordinator.HasUnsavedChanges);
        Assert.True(coordinator.IsPrepared);

        var afterCommit = await coordinator.UndoAsync();
        Assert.Equal(RollCallOperationOutcome.Rejected, afterCommit.Outcome);
        Assert.Equal(1, Volatile.Read(ref calls));
        coordinator.CancelStopPreparation();
        Assert.True(coordinator.IsEditable);
        Assert.False(coordinator.IsPrepared);
        var afterCancel = await coordinator.UndoAsync();
        Assert.Equal(RollCallOperationOutcome.Applied, afterCancel.Outcome);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal(3, coordinator.PersistedRevision);
        coordinator.Dispose();
    }

    [Fact]
    public async Task StopPreparationRetriesDirtySnapshotAndCancelRestoresEditing()
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("甲", "01"), new("乙", "02")], "archive-a", 1)),
            SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Failed("只读")),
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();

        var draw = await coordinator.DrawAsync();
        Assert.Equal(RollCallOperationOutcome.SaveFailed, draw.Outcome);
        Assert.True(coordinator.HasUnsavedChanges);
        Assert.Equal(1, coordinator.PersistedRevision);
        Assert.Equal(2, coordinator.CurrentRevision);

        var prepared = await coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);
        Assert.Equal(ExtensionStopPreparationStatus.Failed, prepared.Status);
        Assert.False(prepared.IsDurable);
        Assert.True(coordinator.IsFrozen);
        Assert.Equal(2, store.Attempts.Count);
        var blocked = await coordinator.UndoAsync();
        Assert.Equal(RollCallOperationOutcome.Rejected, blocked.Outcome);
        Assert.True(coordinator.HasUnsavedChanges);

        coordinator.CancelStopPreparation();
        Assert.True(coordinator.IsEditable);
        store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Saved());
        var retry = await coordinator.RetrySaveAsync();

        Assert.Equal(RollCallOperationOutcome.Applied, retry.Outcome);
        Assert.Equal(2, store.Saves.Last().Revision);
        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.False(coordinator.HasUnsavedChanges);
        var second = await coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);
        Assert.Equal(ExtensionStopPreparationStatus.NoChanges, second.Status);
        Assert.True(coordinator.IsPrepared);
    }

    [Fact]
    public async Task IndependentCancellationOfPreviousPreparation_IsFailureNotCallerTimeout_AndRecovers()
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("甲", "01")], "archive-a", 1)),
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();
        var previous = Task.FromCanceled<ExtensionStopPreparationResult>(new CancellationToken(canceled: true));
        typeof(RollCallCoordinator).GetField("inFlightPreparation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(coordinator, previous);

        // 调用方令牌没有取消；异常来自被等待的上一轮准备任务自身。不得误报为调用方等待超时。
        var result = await coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);

        Assert.Equal(ExtensionStopPreparationStatus.Failed, result.Status);
        Assert.NotEqual(ExtensionStopPreparationStatus.TimedOut, result.Status);
        Assert.False(result.IsDurable);
        Assert.False(coordinator.IsPrepared);
        Assert.True(coordinator.IsFrozen);
        coordinator.CancelStopPreparation();
        Assert.False(coordinator.IsFrozen);

        // 失败后撤销本轮冻结即可重新准备；已结束的失败前一任务不应永久毒化协调器。
        var retry = await coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);
        Assert.Equal(ExtensionStopPreparationStatus.NoChanges, retry.Status);
        Assert.True(retry.IsDurable);
        Assert.True(coordinator.IsPrepared);
        coordinator.Dispose();
    }

    [Fact]
    public async Task StopTimeoutDoesNotAbandonInFlightWriteOrLetOlderRevisionOverwriteNewer()
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("甲", "01"), new("乙", "02")], "archive-a", 1)),
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.SaveHandler = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return gate.Task;
            }
            return Task.FromResult(RollCallSaveResult.Saved());
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();
        var draw = coordinator.DrawAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var prepared = await coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, cancellation.Token);

        Assert.Equal(ExtensionStopPreparationStatus.TimedOut, prepared.Status);
        Assert.False(prepared.IsDurable);
        Assert.True(coordinator.IsFrozen);
        coordinator.CancelStopPreparation();
        Assert.True(coordinator.IsEditable);
        var undo = coordinator.UndoAsync();
        await Task.Delay(50);
        Assert.False(undo.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref calls));

        gate.SetResult(RollCallSaveResult.Saved());
        var drawResult = await draw;
        var undoResult = await undo;

        Assert.Equal(RollCallOperationOutcome.Applied, drawResult.Outcome);
        Assert.Equal(RollCallOperationOutcome.Applied, undoResult.Outcome);
        Assert.Equal([2L, 3L], store.Saves.Select(item => item.Revision).ToArray());
        Assert.Equal(3, coordinator.PersistedRevision);
        Assert.Null(coordinator.Session.Current);
        Assert.All(coordinator.Session.Students, student => Assert.Equal(RollCallStatus.Pending, student.Status));
        Assert.False(coordinator.HasUnsavedChanges);
    }

    private const string LegacyArchiveWithAmbiguousEvent = """{"Students":[{"Name":"李四","StudentId":"02","ClassName":"二班","Status":0},{"Name":"李四","StudentId":"02","ClassName":"二班","Status":0}],"Events":[{"Time":"2026-01-02T03:04:05+08:00","Name":"李四","StudentId":"02","Status":1}]}""";

    [Fact]
    public async Task LegacyArchiveWithUnresolvedEventCanDrawSaveAndReloadWithoutLosingHistory()
    {
        var root = RollCallTestData.NewRoot("rollcall-legacy-unresolved-draw");
        try
        {
            var primary = Path.Combine(root, "primary");
            await RollCallTestData.WriteTextAsync(primary, LegacyArchiveWithAmbiguousEvent);
            var store = new FileRollCallStore(() => new[] { primary });
            using var coordinator = new RollCallCoordinator(store);

            await coordinator.EnsureLoadedAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
            var unresolved = Assert.Single(coordinator.Session.Events);
            Assert.Equal(string.Empty, unresolved.StudentKey);
            Assert.True(unresolved.LegacyUnresolved);

            var draw = await coordinator.DrawAsync();

            Assert.True(draw.Outcome == RollCallOperationOutcome.Applied, draw.Error);
            Assert.False(coordinator.HasUnsavedChanges);
            Assert.Equal(1, coordinator.PersistedRevision);
            var loaded = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.Equal(RollCallDocumentFormat.CurrentSchemaVersion, loaded.Snapshot!.SchemaVersion);
            Assert.Equal(1, loaded.Snapshot.Revision);
            Assert.Equal(2, loaded.Snapshot.Events.Count);
            var persistedUnresolved = loaded.Snapshot.Events.Single(item => item.LegacyUnresolved);
            Assert.Equal(string.Empty, persistedUnresolved.StudentKey);
            Assert.Equal("李四", persistedUnresolved.Name);
            var firstNewEvent = loaded.Snapshot.Events.Single(item => !item.LegacyUnresolved);
            Assert.Contains(loaded.Snapshot.Students, student => student.Key == firstNewEvent.StudentKey);

            using var reloadedCoordinator = new RollCallCoordinator(store);
            await reloadedCoordinator.EnsureLoadedAsync();
            var secondDraw = await reloadedCoordinator.DrawAsync();

            Assert.True(secondDraw.Outcome == RollCallOperationOutcome.Applied, secondDraw.Error);
            Assert.Equal(2, reloadedCoordinator.PersistedRevision);
            var reloaded = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, reloaded.Status);
            Assert.Equal(2, reloaded.Snapshot!.Revision);
            Assert.Equal(3, reloaded.Snapshot.Events.Count);
            Assert.Single(reloaded.Snapshot.Events, item => item.LegacyUnresolved && item.StudentKey == string.Empty);
            Assert.All(reloaded.Snapshot.Events.Where(item => !item.LegacyUnresolved), item =>
                Assert.Contains(reloaded.Snapshot.Students, student => student.Key == item.StudentKey));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task LegacyRecoveryWithUnresolvedEventWritesBackCurrentArchiveAndRemainsEditable()
    {
        var root = RollCallTestData.NewRoot("rollcall-legacy-unresolved-writeback");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            await RollCallTestData.WriteTextAsync(recovery, LegacyArchiveWithAmbiguousEvent);
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            using var coordinator = new RollCallCoordinator(store);

            var loaded = await coordinator.EnsureLoadedAsync();

            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.False(coordinator.HasUnsavedChanges);
            Assert.Equal(1, coordinator.PersistedRevision);
            Assert.Contains("已写回", loaded.Warning);
            var primaryJson = await File.ReadAllTextAsync(Path.Combine(primary, "session.json"));
            Assert.Contains("\"SchemaVersion\": 1", primaryJson);
            Assert.Contains("\"LegacyUnresolved\": true", primaryJson);
            var stored = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, stored.Status);
            Assert.Equal(1, stored.Snapshot!.Revision);
            var unresolved = Assert.Single(stored.Snapshot.Events);
            Assert.True(unresolved.LegacyUnresolved);
            Assert.Equal(string.Empty, unresolved.StudentKey);

            var draw = await coordinator.DrawAsync();

            Assert.True(draw.Outcome == RollCallOperationOutcome.Applied, draw.Error);
            Assert.Equal(2, coordinator.PersistedRevision);
            Assert.False(coordinator.HasUnsavedChanges);
            Assert.Equal(2, (await store.LoadAsync()).Snapshot!.Events.Count);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task ChoosingLegacyPrimaryPersistsNewIdentityAndMovesUnselectedLegacyRecoveryAside()
    {
        var root = RollCallTestData.NewRoot("rollcall-coordinator-legacy-primary");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var oldSession = new RollCallSession([new("旧甲", "01", "一班")]);
            oldSession.DrawNext();
            var otherSession = new RollCallSession([new("乙一", "02", "二班"), new("乙二", "03", "二班")]);
            otherSession.DrawNext();
            await RollCallTestData.WriteTextAsync(primary, RollCallTestData.Json(oldSession.Snapshot()));
            var otherJson = RollCallTestData.Json(otherSession.Snapshot());
            await RollCallTestData.WriteTextAsync(recovery, otherJson);
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            var coordinator = new RollCallCoordinator(store);

            await coordinator.EnsureLoadedAsync();
            Assert.Equal(RollCallLoadStatus.NeedsChoice, coordinator.LoadResult!.Status);
            Assert.Equal(2, coordinator.Candidates.Count);
            Assert.False(coordinator.IsEditable);
            var rejected = await coordinator.DrawAsync();
            Assert.Equal(RollCallOperationOutcome.Rejected, rejected.Outcome);

            var result = await coordinator.SelectRecoveryCandidateAsync(coordinator.Candidates[0]);

            Assert.True(result.Selected, result.Error);
            Assert.True(result.Persisted, result.Error);
            Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
            Assert.Equal(1, coordinator.PersistedRevision);
            Assert.NotEmpty(coordinator.ArchiveId);
            Assert.Equal("旧甲", coordinator.Session.Current!.Name);
            Assert.Contains("另存为", result.Warning);

            var loaded = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.Null(loaded.Warning);
            Assert.Equal(1, loaded.Snapshot!.Revision);
            Assert.Equal(coordinator.ArchiveId, loaded.Snapshot.ArchiveId);
            Assert.False(File.Exists(Path.Combine(recovery, "session.json")));
            var unselected = Directory.GetFiles(recovery, "session.unselected-*.json");
            Assert.Single(unselected);
            Assert.Equal(otherJson, await File.ReadAllTextAsync(unselected[0]));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task ChoosingRecoveryCopyPreservesExistingPrimaryBeforeOverwritingIt()
    {
        var root = RollCallTestData.NewRoot("rollcall-coordinator-legacy-recovery");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var oldSession = new RollCallSession([new("旧甲", "01", "一班")]);
            oldSession.DrawNext();
            var otherSession = new RollCallSession([new("乙一", "02", "二班"), new("乙二", "03", "二班")]);
            otherSession.DrawNext();
            var oldJson = RollCallTestData.Json(oldSession.Snapshot());
            var otherJson = RollCallTestData.Json(otherSession.Snapshot());
            await RollCallTestData.WriteTextAsync(primary, oldJson);
            await RollCallTestData.WriteTextAsync(recovery, otherJson);
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            var coordinator = new RollCallCoordinator(store);
            await coordinator.EnsureLoadedAsync();
            Assert.Equal(RollCallCandidateSource.RecoveryCopy, coordinator.Candidates[1].Source);

            var result = await coordinator.SelectRecoveryCandidateAsync(coordinator.Candidates[1]);

            Assert.True(result.Selected, result.Error);
            Assert.True(result.Persisted, result.Error);
            Assert.Equal(["乙一", "乙二"], coordinator.Session.Students.Select(student => student.Name).ToArray());
            var previous = Directory.GetFiles(primary, "session.previous-*.json");
            Assert.Single(previous);
            Assert.Equal(oldJson, await File.ReadAllTextAsync(previous[0]));
            var loaded = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.Equal(1, loaded.Snapshot!.Revision);
            Assert.Equal(coordinator.ArchiveId, loaded.Snapshot.ArchiveId);
            Assert.False(File.Exists(Path.Combine(recovery, "session.json")));
            Assert.Single(Directory.GetFiles(recovery, "session.unselected-*.json"));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task CorruptPrimaryIsPreservedOnRecoveryAndStaleRosterCannotReturnAfterReCorruption()
    {
        var root = RollCallTestData.NewRoot("rollcall-coordinator-corrupt");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            await RollCallTestData.WriteTextAsync(primary, "{broken");
            var session = new RollCallSession([new("新甲", "01", "一班"), new("新乙", "02", "一班")]);
            session.DrawNext();
            await RollCallTestData.WriteAsync(recovery, RollCallTestData.Document(session, "archive-a", 2));
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            var coordinator = new RollCallCoordinator(store);

            await coordinator.EnsureLoadedAsync();

            Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
            Assert.Equal(3, coordinator.PersistedRevision);
            Assert.False(coordinator.HasUnsavedChanges);
            Assert.NotNull(coordinator.Session.Current);
            var previous = Directory.GetFiles(primary, "session.previous-*.json");
            Assert.Single(previous);
            Assert.Equal("{broken", await File.ReadAllTextAsync(previous[0]));
            Assert.False(File.Exists(Path.Combine(recovery, "session.json")));
            var primaryJson = await File.ReadAllTextAsync(Path.Combine(primary, "session.json"));
            Assert.Contains("\"Revision\": 3", primaryJson);

            // 主档再次损坏：旧恢复副本已清理，不得复活成“看起来正常”的旧名单。
            await File.WriteAllTextAsync(Path.Combine(primary, "session.json"), "{broken-again");
            var second = new RollCallCoordinator(store);
            await second.EnsureLoadedAsync();
            Assert.Equal(RollCallLoadStatus.Corrupt, second.LoadResult!.Status);
            Assert.Null(second.LoadResult.Snapshot);
            Assert.False(second.IsEditable);
            Assert.Null(second.Session.Current);
            var rejected = await second.DrawAsync();
            Assert.Equal(RollCallOperationOutcome.Rejected, rejected.Outcome);

            // 显式“保留损坏文件并新建名单”只能改名保留原件，不能静默删除。
            var reset = await second.IgnoreCorruptAndStartFreshAsync();
            Assert.True(reset.Selected, reset.Error);
            Assert.Equal(RollCallLoadStatus.Empty, second.LoadResult!.Status);
            Assert.True(second.IsEditable);
            Assert.Empty(second.Session.Students);
            var preserved = Directory.GetFiles(primary, "session.previous-*.json");
            Assert.Equal(2, preserved.Length);
            Assert.Contains(preserved, path => File.ReadAllText(path) == "{broken-again");
            Assert.False(File.Exists(Path.Combine(primary, "session.json")));

            var replaced = await second.ReplaceRosterAsync([new("新名单")]);
            Assert.True(replaced.Replaced, replaced.Error);
            Assert.Equal(1, second.PersistedRevision);
            Assert.NotEmpty(second.ArchiveId);
            Assert.True(File.Exists(Path.Combine(primary, "session.json")));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task ImportFromEmptyTransitionsToLoadedAndFailedLaterSaveCanBeRetried()
    {
        var store = new FakeStore { LoadResult = RollCallLoadResult.Empty };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();
        Assert.Equal(RollCallLoadStatus.Empty, coordinator.LoadResult!.Status);

        var replaced = await coordinator.ReplaceRosterAsync([new("甲", "01"), new("乙", "02")]);
        Assert.True(replaced.Replaced, replaced.Error);
        Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
        Assert.Equal(1, coordinator.PersistedRevision);
        Assert.False(coordinator.HasUnsavedChanges);

        store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Failed("只读"));
        var draw = await coordinator.DrawAsync();
        Assert.Equal(RollCallOperationOutcome.SaveFailed, draw.Outcome);
        Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
        Assert.True(coordinator.HasUnsavedChanges);

        store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Saved());
        var retry = await coordinator.RetrySaveAsync();
        Assert.Equal(RollCallOperationOutcome.Applied, retry.Outcome);
        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.False(coordinator.HasUnsavedChanges);
        Assert.Equal(RollCallLoadStatus.Loaded, coordinator.LoadResult!.Status);
        Assert.Null(coordinator.LoadResult.Warning);
    }
    [Fact]
    public async Task PluginImplementsOptionalStopPreparationAndReportsNoChangesBeforeStart()
    {
        object plugin = new RollCallPlugin();
        var preparation = Assert.IsAssignableFrom<IExtensionStopPreparation>(plugin);

        var result = await preparation.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);

        Assert.Equal(ExtensionStopPreparationStatus.NoChanges, result.Status);
        preparation.CancelStopPreparation();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealInFlightWriteTimedOutThenRecoveredEditingAndNextPreparationOwnsLateResult(bool firstSucceeds)
    {
        var store = new FakeStore
        {
            LoadResult = RollCallLoadResult.Loaded(RollCallTestData.Document([new("甲", "01"), new("乙", "02")], "archive-a", 1)),
        };
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.SaveHandler = (_, _) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) return Task.FromResult(RollCallSaveResult.Failed("模拟第一次普通保存失败，保留脏修改。"));
            if (call == 2)
            {
                enteredA.TrySetResult();
                return releaseA.Task;
            }
            return Task.FromResult(RollCallSaveResult.Saved());
        };
        var coordinator = new RollCallCoordinator(store);
        await coordinator.EnsureLoadedAsync();
        var draw = await coordinator.DrawAsync();
        Assert.Equal(RollCallOperationOutcome.SaveFailed, draw.Outcome);
        Assert.True(coordinator.HasUnsavedChanges);

        using var timedOut = new CancellationTokenSource();
        var preparationA = coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, timedOut.Token);
        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(5));
        timedOut.Cancel();
        // 超时方（运行时 WaitAsync）先放弃等待并调用取消；底层 A 的写盘仍卡在 releaseA。
        await Task.Delay(30);
        Assert.False(preparationA.IsCompleted);
        coordinator.CancelStopPreparation();
        Assert.True(coordinator.IsEditable);
        Assert.False(coordinator.IsFrozen);
        Assert.False(coordinator.IsPrepared);

        var preparationB = coordinator.PrepareForStopAsync(ExtensionStopReason.Exit, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(preparationB.IsCompleted); // B 必须等待仍在写盘的 A，而不是并发进入同一存储
        Assert.True(coordinator.IsFrozen);
        Assert.False(coordinator.IsPrepared);

        releaseA.SetResult(firstSucceeds ? RollCallSaveResult.Saved() : RollCallSaveResult.Failed("模拟已经开始的写入失败。"));
        var resultA = await preparationA.WaitAsync(TimeSpan.FromSeconds(5));
        var resultB = await preparationB.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ExtensionStopPreparationStatus.Failed, resultA.Status);
        Assert.False(resultA.IsDurable);
        Assert.Equal(ExtensionStopPreparationStatus.Persisted, resultB.Status);
        Assert.True(coordinator.IsPrepared);
        Assert.False(coordinator.IsEditable);
        Assert.False(coordinator.IsFrozen && !coordinator.IsPrepared);
        Assert.False(coordinator.HasUnsavedChanges);
        Assert.Equal(2, coordinator.PersistedRevision);
        Assert.Single(store.Saves);
        Assert.Equal(2, store.Saves[0].Revision);
        // A 已经真实成功时不再重复提交同一修订；A 失败时 B 在同一修订上重试并成功。
        Assert.Equal(firstSucceeds ? 2 : 3, Volatile.Read(ref calls));
    }

    private sealed class FakeStore : IRollCallStore
    {
        private readonly object sync = new();

        public RollCallLoadResult LoadResult { get; set; } = RollCallLoadResult.Empty;

        public Func<RollCallSnapshot, CancellationToken, Task<RollCallSaveResult>>? SaveHandler { get; set; }

        public List<RollCallSnapshot> Attempts { get; } = new();

        public List<RollCallSnapshot> Saves { get; } = new();

        public Task<RollCallLoadResult> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(LoadResult);

        public async Task<RollCallSaveResult> SaveAsync(RollCallSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            lock (sync) Attempts.Add(snapshot);
            var handler = SaveHandler;
            var result = handler is null ? RollCallSaveResult.Saved() : await handler(snapshot, cancellationToken);
            if (result.Success)
            {
                lock (sync) Saves.Add(snapshot);
            }
            return result;
        }

        public Task<string?> PreserveExistingFilesAsync(bool includeRecoveryCopies, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }
}