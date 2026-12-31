using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClassIsland.Shared.Helpers;

namespace ExusiAI.ClassIsland.Tests;

public sealed class ConfigGenerationStoreTests
{
    private static readonly string[] Names = ["Settings.json", "Automations.json", "Profile.json", "Components.json"];

    [Fact]
    public void Commit_ReplacesAllFourFilesAndRemovesJournal()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);

            store.Commit(BuildFiles(root, "new"));

            AssertGeneration(root, "new");
            Assert.False(File.Exists(store.JournalPath));
            Assert.True(!Directory.Exists(store.TransactionRoot) || !Directory.EnumerateFileSystemEntries(store.TransactionRoot).Any());
            foreach (var name in Names)
            {
                Assert.Equal(new[] { "old-" + name }, ReadSaved(Path.Combine(root, name + ".bak")));
                Assert.Empty(Directory.GetFiles(root, name + "*.tmp"));
            }
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_FailureWhenThirdTargetReplaces_RollsBackWholeGeneration()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            var armed = true;
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (armed && stage == AtomicWriteStage.BeforeReplace &&
                    path.EndsWith("Components.json", StringComparison.OrdinalIgnoreCase))
                {
                    armed = false;
                    throw new IOException("注入：第三项替换失败");
                }
            };

            var exception = Assert.Throws<ConfigGenerationCommitException>(() => store.Commit(BuildFiles(root, "new")));

            Assert.True(exception.RollbackCompleted);
            Assert.Equal("注入：第三项替换失败", exception.InnerException?.Message);
            AssertGeneration(root, "old");
            Assert.False(File.Exists(store.JournalPath));
            Assert.True(!Directory.Exists(store.TransactionRoot) || !Directory.EnumerateFileSystemEntries(store.TransactionRoot).Any());
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_WithBomUtf16OldGeneration_BacksUpExactBytesAndPublishesAllNewFiles()
    {
        var root = CreateTempDirectory();
        try
        {
            var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            var oldBytes = new Dictionary<string, byte[]>();
            foreach (var name in Names)
            {
                var path = Path.Combine(root, name);
                File.WriteAllText(path, JsonSerializer.Serialize(new[] { "old-" + name }), utf16);
                oldBytes[name] = File.ReadAllBytes(path);
                Assert.Equal(new byte[] { 0xFF, 0xFE }, oldBytes[name].Take(2));
            }
            var store = new ConfigGenerationStore(root);

            store.Commit(BuildFiles(root, "new"));

            AssertGeneration(root, "new");
            foreach (var name in Names)
            {
                Assert.Equal(oldBytes[name], File.ReadAllBytes(Path.Combine(root, name + ".bak")));
                Assert.Empty(Directory.GetFiles(root, name + "*.tmp"));
            }
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedAfterCrashBeforeAnyReplace_RestoresOldGeneration()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalPrepared)
                    throw new ConfigGenerationSimulatedCrashException("注入：Prepared 后进程消失");
            };

            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            Assert.True(File.Exists(store.JournalPath));
            AssertGeneration(root, "old");

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.RolledBack, recovery.State);
            AssertGeneration(root, "old");
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedAfterSecondReplacement_RollsBackAllFour()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Automations.json", StringComparison.OrdinalIgnoreCase))
                    throw new ConfigGenerationSimulatedCrashException("注入：第二项替换后进程消失");
            };

            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            Assert.Equal(new[] { "new-Settings.json" }, ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(new[] { "new-Automations.json" }, ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(new[] { "old-Profile.json" }, ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.True(File.Exists(store.JournalPath));

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.RolledBack, recovery.State);
            AssertGeneration(root, "old");
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_CommittedAfterCrash_RollsForwardAllFour()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalCommitted)
                    throw new ConfigGenerationSimulatedCrashException("注入：Committed 后清理前进程消失");
            };

            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            Assert.True(File.Exists(store.JournalPath));
            AssertGeneration(root, "new");
            // 已提交后目标缺失属于可补齐的旧代/新代/缺失状态，整代补齐新代。
            File.Delete(Path.Combine(root, "Components.json"));

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, recovery.State);
            AssertGeneration(root, "new");
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_CommittedWithCorruptUnusedStaging_KeepsNewGenerationAndCleansJournal()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalCommitted)
                    throw new ConfigGenerationSimulatedCrashException("注入：Committed 后清理前进程消失");
            };

            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var staged = Directory.GetFiles(Path.Combine(transaction, "new")).OrderBy(x => x).ToArray();
            Assert.Equal(4, staged.Length);
            File.WriteAllText(staged[1], "corrupt");

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, recovery.State);
            Assert.False(recovery.CleanupPending);
            AssertGeneration(root, "new");
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedFirstRun_RestoresOldAndDeletesNewlyCreatedTargets()
    {
        var root = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "Settings.json"), JsonSerializer.Serialize(new[] { "old-Settings.json" }));
            File.WriteAllText(Path.Combine(root, "Profile.json"), JsonSerializer.Serialize(new[] { "old-Profile.json" }));
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Automations.json", StringComparison.OrdinalIgnoreCase))
                    throw new ConfigGenerationSimulatedCrashException("注入：首次创建新档后进程消失");
            };

            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            Assert.True(File.Exists(Path.Combine(root, "Automations.json")));

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.RolledBack, recovery.State);
            Assert.Equal(new[] { "old-Settings.json" }, ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(new[] { "old-Profile.json" }, ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.False(File.Exists(Path.Combine(root, "Automations.json")));
            Assert.False(File.Exists(Path.Combine(root, "Components.json")));
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_WithoutJournal_LeavesLegacyFilesByteForByteUntouched()
    {
        var root = CreateTempDirectory();
        try
        {
            var before = new Dictionary<string, byte[]>();
            for (var i = 0; i < Names.Length; i++)
            {
                var path = Path.Combine(root, Names[i]);
                var bytes = Encoding.UTF8.GetBytes("{\"legacy\":true,\"index\":" + i + "}");
                File.WriteAllBytes(path, bytes);
                before[path] = bytes;
            }
            var store = new ConfigGenerationStore(root);

            var recovery = store.Recover();

            Assert.Equal(ConfigGenerationRecoveryState.NothingToRecover, recovery.State);
            foreach (var pair in before)
                Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
            Assert.False(Directory.Exists(store.TransactionRoot));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_AfterCommitAndRollbackBothFail_ResolvesOldTransactionBeforeCommittingNextGeneration()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            var failure = FailCommitAndPartialRollback(root, store);

            Assert.False(failure.RollbackCompleted);
            Assert.NotEmpty(failure.RollbackErrors);
            Assert.True(File.Exists(store.JournalPath));
            Assert.Equal(new[] { "old-Settings.json" }, ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(new[] { "old-Automations.json" }, ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(new[] { "old-Profile.json" }, ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(new[] { "new-Components.json" }, ReadSaved(Path.Combine(root, "Components.json")));
            var oldTransaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));

            // 磁盘恢复后，下一次提交必须先自动解决旧 Prepared 事务，而不是覆盖唯一恢复日志。
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            store.Commit(BuildFiles(root, "later"));

            AssertGeneration(root, "later");
            Assert.False(File.Exists(store.JournalPath));
            Assert.False(Directory.Exists(oldTransaction));
            Assert.True(!Directory.Exists(store.TransactionRoot) ||
                        !Directory.EnumerateFileSystemEntries(store.TransactionRoot).Any());
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_WhenOldTransactionStillCannotRecover_RefusesWriteAndPreservesJournalAndMixedTargets()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            var failure = FailCommitAndPartialRollback(root, store);
            Assert.False(failure.RollbackCompleted);

            var oldTransaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            File.WriteAllText(Path.Combine(oldTransaction, "old", "3.bin"), "corrupt-old-backup");
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            var journalBefore = File.ReadAllBytes(store.JournalPath);
            var targetsBefore = Names.Select(name => File.ReadAllBytes(Path.Combine(root, name))).ToArray();
            Assert.NotEqual(targetsBefore[0], targetsBefore[3]);

            var refused = Assert.Throws<InvalidOperationException>(() => store.Commit(BuildFiles(root, "later")));

            Assert.Contains("拒绝", refused.Message, StringComparison.Ordinal);
            Assert.Equal(journalBefore, File.ReadAllBytes(store.JournalPath));
            for (var index = 0; index < Names.Length; index++)
            {
                Assert.Equal(targetsBefore[index], File.ReadAllBytes(Path.Combine(root, Names[index])));
                Assert.DoesNotContain("later", File.ReadAllText(Path.Combine(root, Names[index])), StringComparison.Ordinal);
            }
            Assert.Equal(new[] { oldTransaction }, Directory.GetDirectories(store.TransactionRoot));
            Assert.True(File.Exists(Path.Combine(oldTransaction, "new", "3.bin")));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_JournalDeleteFailsOnce_ReportsCommittedCleanupPending_RecoverTwiceThenNextCommitSucceeds()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            var failOnce = 1;
            ConfigGenerationStore.CleanupFaultInjector = path =>
            {
                if (path == store.JournalPath && Interlocked.Exchange(ref failOnce, 0) == 1)
                    throw new IOException("注入：日志写成功后仅删除日志失败一次");
            };

            var result = store.Commit(BuildFiles(root, "new"));

            Assert.True(result.Committed);
            Assert.True(result.CleanupPending);
            Assert.True(result.JournalActive);
            Assert.True(File.Exists(store.JournalPath));
            Assert.Equal("Committed", ReadJournalState(store));
            AssertGeneration(root, "new");

            ConfigGenerationStore.CleanupFaultInjector = null;
            var fresh = new ConfigGenerationStore(root);
            var first = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, first.State);
            Assert.False(first.CleanupPending);
            AssertGeneration(root, "new");
            Assert.False(File.Exists(fresh.JournalPath));
            var second = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.NothingToRecover, second.State);
            AssertGeneration(root, "new");

            var later = fresh.Commit(BuildFiles(root, "later"));
            Assert.True(later.Committed);
            Assert.False(later.CleanupPending);
            Assert.False(later.JournalActive);
            AssertGeneration(root, "later");
            Assert.False(File.Exists(fresh.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.CleanupFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_JournalDeleteKeepsFailing_ReportsCommitted_BlocksOrdinaryWrites_RefusesNextCommitUntilCleanupWorks()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            var failCleanup = true;
            ConfigGenerationStore.CleanupFaultInjector = path =>
            {
                if (failCleanup && path == store.JournalPath)
                    throw new IOException("注入：持续无法删除日志");
            };

            var result = store.Commit(BuildFiles(root, "new"));
            Assert.True(result.Committed);
            Assert.True(result.CleanupPending);
            Assert.True(result.JournalActive);
            Assert.Equal("Committed", ReadJournalState(store));
            AssertGeneration(root, "new");
            var settingsBefore = File.ReadAllBytes(Path.Combine(root, Names[0]));
            var blockedWrite = Assert.Throws<ConfigureFileHelper.ConfigWriteFrozenException>(() =>
                ConfigureFileHelper.SaveConfig(Path.Combine(root, Names[0]), new[] { "ordinary-write-during-cleanup" }));
            Assert.Equal(settingsBefore, File.ReadAllBytes(Path.Combine(root, Names[0])));

            var fresh = new ConfigGenerationStore(root);
            var journalBefore = File.ReadAllBytes(fresh.JournalPath);
            var first = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, first.State);
            Assert.True(first.CleanupPending);
            AssertGeneration(root, "new");
            var second = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, second.State);
            Assert.True(second.CleanupPending);
            AssertGeneration(root, "new");
            Assert.Equal(journalBefore, File.ReadAllBytes(fresh.JournalPath));
            Assert.Throws<ConfigureFileHelper.ConfigWriteFrozenException>(() =>
                ConfigureFileHelper.SaveConfig(Path.Combine(root, Names[0]), new[] { "ordinary-write-after-recover-pending" }));

            var refused = Assert.Throws<InvalidOperationException>(() => fresh.Commit(BuildFiles(root, "later")));
            Assert.Contains("活动恢复日志", refused.Message, StringComparison.Ordinal);
            AssertGeneration(root, "new");
            Assert.Equal(journalBefore, File.ReadAllBytes(fresh.JournalPath));
            Assert.DoesNotContain("later", File.ReadAllText(Path.Combine(root, Names[0])), StringComparison.Ordinal);

            failCleanup = false;
            var later = fresh.Commit(BuildFiles(root, "later"));
            Assert.True(later.Committed);
            Assert.False(later.CleanupPending);
            AssertGeneration(root, "later");
            Assert.False(File.Exists(fresh.JournalPath));
            Assert.True(!Directory.Exists(fresh.TransactionRoot) || !Directory.EnumerateFileSystemEntries(fresh.TransactionRoot).Any());
            ConfigureFileHelper.SaveConfig(Path.Combine(root, Names[0]), new[] { "ordinary-write-after-cleanup" });
            Assert.Equal(new[] { "ordinary-write-after-cleanup" }, ReadSaved(Path.Combine(root, Names[0])));
        }
        finally
        {
            ConfigGenerationStore.CleanupFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_RollbackSucceededButCleanupFails_StillReportsRolledBack_ColdRecoverNeverResurrectsNew()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            var failCleanup = true;
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeReplace && path.EndsWith("Components.json", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("注入：第三项替换失败，触发整代回滚");
            };
            ConfigGenerationStore.CleanupFaultInjector = path =>
            {
                if (failCleanup && path == store.JournalPath)
                    throw new IOException("注入：回滚后清理日志失败");
            };

            var failure = Assert.Throws<ConfigGenerationCommitException>(() => store.Commit(BuildFiles(root, "new")));
            Assert.True(failure.RollbackCompleted);
            Assert.Contains("已整代回滚", failure.Message, StringComparison.Ordinal);
            AssertGeneration(root, "old");
            Assert.True(File.Exists(store.JournalPath));
            Assert.Equal("Prepared", ReadJournalState(store));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            AtomicFileWriter.FaultInjector = null;

            var fresh = new ConfigGenerationStore(root);
            var first = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledBack, first.State);
            Assert.True(first.CleanupPending);
            AssertGeneration(root, "old");
            Assert.True(File.Exists(fresh.JournalPath));
            var second = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledBack, second.State);
            Assert.True(second.CleanupPending);
            AssertGeneration(root, "old");

            var refused = Assert.Throws<InvalidOperationException>(() => fresh.Commit(BuildFiles(root, "later")));
            Assert.Contains("活动恢复日志", refused.Message, StringComparison.Ordinal);
            AssertGeneration(root, "old");
            Assert.Equal("Prepared", ReadJournalState(fresh));

            failCleanup = false;
            var later = fresh.Commit(BuildFiles(root, "later"));
            Assert.True(later.Committed);
            Assert.False(later.CleanupPending);
            AssertGeneration(root, "later");
            Assert.False(File.Exists(fresh.JournalPath));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.CleanupFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_CommittedMixedGenerationWithCorruptRequiredStaging_KeepsCommittedDirectionUntilMaterialRestored()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalCommitted)
                    throw new ConfigGenerationSimulatedCrashException("注入：Committed 后清理前进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var staged = Directory.GetFiles(Path.Combine(transaction, "new")).OrderBy(x => x).ToArray();
            var originalStaged = File.ReadAllBytes(staged[1]);
            File.WriteAllText(staged[1], "corrupt");
            File.Delete(Path.Combine(root, Names[1]));
            var originalSeed = File.ReadAllBytes(staged[0]);

            var fresh = new ConfigGenerationStore(root);
            var first = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, first.State);
            Assert.Contains("不会自动退回旧代", first.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(new[] { "new-Settings.json" }, ReadSaved(Path.Combine(root, Names[0])));
            Assert.False(File.Exists(Path.Combine(root, Names[1])));
            Assert.Equal(new[] { "new-Profile.json" }, ReadSaved(Path.Combine(root, Names[2])));
            Assert.Equal(new[] { "new-Components.json" }, ReadSaved(Path.Combine(root, Names[3])));
            Assert.Equal("Committed", ReadJournalState(fresh));
            Assert.Equal(originalSeed, File.ReadAllBytes(staged[0]));
            Assert.Throws<ConfigureFileHelper.ConfigWriteFrozenException>(() =>
                ConfigureFileHelper.SaveConfig(Path.Combine(root, Names[0]), new[] { "third-version-during-pending-recovery" }));

            File.WriteAllBytes(staged[1], originalStaged);
            var second = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, second.State);
            Assert.False(second.CleanupPending);
            AssertGeneration(root, "new");
            var third = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.NothingToRecover, third.State);
            AssertGeneration(root, "new");
            var later = fresh.Commit(BuildFiles(root, "later"));
            Assert.True(later.Committed);
            Assert.False(later.CleanupPending);
            AssertGeneration(root, "later");
            Assert.False(File.Exists(fresh.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("locked")]
    public void Recover_CommittedAllTargetsNew_IgnoresUnusedStagingMaterialAndKeepsNewGeneration(string damage)
    {
        var root = CreateTempDirectory();
        FileStream? hold = null;
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalCommitted)
                    throw new ConfigGenerationSimulatedCrashException("注入：Committed 后清理前进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var staged = Directory.GetFiles(Path.Combine(transaction, "new")).OrderBy(x => x).ToArray()[2];
            if (damage == "missing") File.Delete(staged);
            else if (damage == "corrupt") File.WriteAllText(staged, "corrupt-unused-redundant-copy");
            else hold = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.None);

            var fresh = new ConfigGenerationStore(root);
            var first = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledForward, first.State);
            Assert.Equal(damage == "locked", first.CleanupPending);
            AssertGeneration(root, "new");
            if (damage == "locked")
            {
                Assert.True(File.Exists(fresh.JournalPath));
                Assert.Equal("Committed", ReadJournalState(fresh));
                hold!.Dispose();
                hold = null;
            }

            var second = fresh.Recover();
            Assert.Equal(damage == "locked" ? ConfigGenerationRecoveryState.RolledForward : ConfigGenerationRecoveryState.NothingToRecover, second.State);
            Assert.False(second.CleanupPending);
            AssertGeneration(root, "new");
            Assert.False(File.Exists(fresh.JournalPath));
            Assert.Equal(ConfigGenerationRecoveryState.NothingToRecover, fresh.Recover().State);
            AssertGeneration(root, "new");
        }
        finally
        {
            hold?.Dispose();
            ConfigGenerationStore.TestFaultInjector = null;
            ConfigGenerationStore.CleanupFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedWithExternalThirdVersion_PreservesSceneAndStopsAutoOverwrite()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Automations.json", StringComparison.OrdinalIgnoreCase))
                    throw new ConfigGenerationSimulatedCrashException("注入：第二项替换后进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var thirdBytes = Encoding.UTF8.GetBytes("[\"external-third-version\"]");
            File.WriteAllBytes(Path.Combine(root, "Profile.json"), thirdBytes);
            var journalBefore = File.ReadAllBytes(store.JournalPath);

            var fresh = new ConfigGenerationStore(root);
            var recovery = fresh.Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(thirdBytes, File.ReadAllBytes(Path.Combine(root, "Profile.json")));
            Assert.Equal(new[] { "new-Settings.json" }, ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(new[] { "new-Automations.json" }, ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(new[] { "old-Components.json" }, ReadSaved(Path.Combine(root, "Components.json")));
            Assert.Equal(journalBefore, File.ReadAllBytes(fresh.JournalPath));
            var conflicts = Directory.GetFiles(Path.Combine(transaction, "conflicts"));
            Assert.Contains(conflicts, path => File.ReadAllBytes(path).SequenceEqual(thirdBytes));

            var again = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, again.State);
            Assert.Equal(thirdBytes, File.ReadAllBytes(Path.Combine(root, "Profile.json")));
            Assert.Equal(journalBefore, File.ReadAllBytes(fresh.JournalPath));

            // 人工把目标恢复到已知旧代后，自动恢复才继续并保持一致。
            File.WriteAllText(Path.Combine(root, "Profile.json"), JsonSerializer.Serialize(new[] { "old-Profile.json" }));
            var retry = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.RolledBack, retry.State);
            AssertGeneration(root, "old");
            Assert.False(File.Exists(fresh.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_CommittedWithExternalThirdVersion_PreservesSceneAndStopsRollForward()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalCommitted)
                    throw new ConfigGenerationSimulatedCrashException("注入：Committed 后清理前进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            File.Delete(Path.Combine(root, "Components.json"));
            var thirdBytes = Encoding.UTF8.GetBytes("[\"external-third-version\"]");
            File.WriteAllBytes(Path.Combine(root, "Settings.json"), thirdBytes);
            var journalBefore = File.ReadAllBytes(store.JournalPath);

            var fresh = new ConfigGenerationStore(root);
            var recovery = fresh.Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(thirdBytes, File.ReadAllBytes(Path.Combine(root, "Settings.json")));
            Assert.False(File.Exists(Path.Combine(root, "Components.json")));
            Assert.Equal(new[] { "new-Automations.json" }, ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(new[] { "new-Profile.json" }, ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(journalBefore, File.ReadAllBytes(fresh.JournalPath));
            Assert.Equal("Committed", ReadJournalState(fresh));
            Assert.Contains(Directory.GetFiles(Path.Combine(transaction, "conflicts")),
                path => File.ReadAllBytes(path).SequenceEqual(thirdBytes));

            var again = fresh.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, again.State);
            Assert.Equal(thirdBytes, File.ReadAllBytes(Path.Combine(root, "Settings.json")));
            Assert.Equal(journalBefore, File.ReadAllBytes(fresh.JournalPath));
        }
        finally
        {
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    private static string ReadJournalState(ConfigGenerationStore store)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(store.JournalPath));
        return document.RootElement.GetProperty("State").GetString() ?? string.Empty;
    }

    private static List<ConfigGenerationFile> BuildFiles(string root, string generation)
        => Names.Select(name => new ConfigGenerationFile(
                Path.Combine(root, name),
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { generation + "-" + name }))))
            .ToList();

    [Fact]
    public void Commit_WhenRecoveryPartiallyRestoresThenFails_RefusesUntilBackupRepaired_PreservesJournalAndRetries()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Automations.json", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ConfigGenerationSimulatedCrashException("注入：第二项目标换新后进程消失");
                }
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "part-new")));
            ConfigGenerationStore.TestFaultInjector = null;
            Assert.Equal(new[] { "part-new-Settings.json" }, ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(new[] { "part-new-Automations.json" }, ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(new[] { "old-Profile.json" }, ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(new[] { "old-Components.json" }, ReadSaved(Path.Combine(root, "Components.json")));

            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var componentsBackup = Path.Combine(transaction, "old", "3.bin");
            var originalBackup = File.ReadAllBytes(componentsBackup);
            File.WriteAllText(componentsBackup, "corrupt-old-backup");
            var journalBefore = File.ReadAllBytes(store.JournalPath);

            var refused = Assert.Throws<InvalidOperationException>(() => store.Commit(BuildFiles(root, "later")));

            Assert.Contains("拒绝", refused.Message, StringComparison.Ordinal);
            Assert.Equal(journalBefore, File.ReadAllBytes(store.JournalPath));
            // 恢复前只读核对全部备份：发现第四项旧备份损坏时不写任何目标，报告失败前保持混合现场原样，保留日志/备份重试。
            Assert.Equal(new[] { "part-new-Settings.json" }, ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(new[] { "part-new-Automations.json" }, ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(new[] { "old-Profile.json" }, ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(new[] { "old-Components.json" }, ReadSaved(Path.Combine(root, "Components.json")));
            Assert.Equal(new[] { transaction }, Directory.GetDirectories(store.TransactionRoot));
            foreach (var name in Names)
                Assert.DoesNotContain("later", File.ReadAllText(Path.Combine(root, name)), StringComparison.Ordinal);

            File.WriteAllBytes(componentsBackup, originalBackup);
            store.Commit(BuildFiles(root, "later"));
            AssertGeneration(root, "later");
            Assert.False(File.Exists(store.JournalPath));
            Assert.True(!Directory.Exists(store.TransactionRoot) ||
                        !Directory.EnumerateFileSystemEntries(store.TransactionRoot).Any());
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_ExternalThirdVersionBeforeLaterTargetReplace_IsPreservedAndReportedNotRolledBack()
    {
        var root = CreateTempDirectory();
        var external = JsonSerializer.Serialize(new[] { "external-Profile.json" });
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                // 前两个正式目标已经换成新代；另一个程序在第三项真正替换前写入完整有效的第三版本。
                if (stage == AtomicWriteStage.BeforeReplace &&
                    path.EndsWith("Profile.json", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(path, external);
                }
            };

            var exception = Assert.Throws<ConfigGenerationCommitException>(() => store.Commit(BuildFiles(root, "new")));

            Assert.False(exception.RollbackCompleted);
            Assert.Contains("外部修改", exception.InnerException?.Message, StringComparison.Ordinal);
            // 外部第三版本一个字节都不能被提交或自动回滚覆盖；已有混合现场保持原样并阻止继续写入。
            Assert.Equal(["external-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(["new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(["new-Automations.json"], ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(["old-Components.json"], ReadSaved(Path.Combine(root, "Components.json")));
            Assert.True(File.Exists(store.JournalPath));
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var conflict = Assert.Single(Directory.GetFiles(Path.Combine(transaction, "conflicts")));
            Assert.Equal(Encoding.UTF8.GetBytes(external), File.ReadAllBytes(conflict));
            var journalBefore = File.ReadAllBytes(store.JournalPath);

            var recovery = store.Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message, StringComparison.Ordinal);
            Assert.Equal(journalBefore, File.ReadAllBytes(store.JournalPath));
            Assert.Equal(["external-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(["new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(["new-Automations.json"], ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(["old-Components.json"], ReadSaved(Path.Combine(root, "Components.json")));
            var refused = Assert.Throws<InvalidOperationException>(() => store.Commit(BuildFiles(root, "later")));
            Assert.Contains("拒绝", refused.Message, StringComparison.Ordinal);
            Assert.Equal(["external-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Commit_ExternalCreationBeforeOriginallyMissingTargetReplace_PreservesThirdVersionAndReportsConflict()
    {
        var root = CreateTempDirectory();
        var external = JsonSerializer.Serialize(new[] { "external-new-Profile.json" });
        try
        {
            WriteOldGeneration(root, "old");
            File.Delete(Path.Combine(root, "Profile.json"));
            var store = new ConfigGenerationStore(root);
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeReplace &&
                    path.EndsWith("Profile.json", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(path, external);
                }
            };

            var exception = Assert.Throws<ConfigGenerationCommitException>(() => store.Commit(BuildFiles(root, "new")));

            Assert.False(exception.RollbackCompleted);
            Assert.Contains("外部创建", exception.InnerException?.Message, StringComparison.Ordinal);
            Assert.Equal(["external-new-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(["new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(["new-Automations.json"], ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(["old-Components.json"], ReadSaved(Path.Combine(root, "Components.json")));
            Assert.True(File.Exists(store.JournalPath));
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var conflict = Assert.Single(Directory.GetFiles(Path.Combine(transaction, "conflicts")));
            Assert.Equal(Encoding.UTF8.GetBytes(external), File.ReadAllBytes(conflict));
            var recovery = store.Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message, StringComparison.Ordinal);
            Assert.Equal(["external-new-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.True(File.Exists(store.JournalPath));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_CommittedRollForward_ExternalThirdVersionBeforeReplace_PreservesSceneAndStops()
    {
        var root = CreateTempDirectory();
        var external = JsonSerializer.Serialize(new[] { "external-Profile.json" });
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, _) =>
            {
                if (point == ConfigGenerationTestPoint.AfterJournalCommitted)
                    throw new ConfigGenerationSimulatedCrashException("注入：提交点后清理前进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            File.WriteAllText(Path.Combine(root, "Profile.json"), JsonSerializer.Serialize(new[] { "old-Profile.json" }));
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeReplace &&
                    path.EndsWith("Profile.json", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(path, external);
                }
            };

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message, StringComparison.Ordinal);
            Assert.Equal(["external-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(["new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(["new-Automations.json"], ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(["new-Components.json"], ReadSaved(Path.Combine(root, "Components.json")));
            Assert.True(File.Exists(store.JournalPath));
            Assert.Contains("\"State\":\"Committed\"", File.ReadAllText(store.JournalPath), StringComparison.Ordinal);
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var conflict = Assert.Single(Directory.GetFiles(Path.Combine(transaction, "conflicts")));
            Assert.Equal(Encoding.UTF8.GetBytes(external), File.ReadAllBytes(conflict));
            var journalBefore = File.ReadAllBytes(store.JournalPath);
            var retry = new ConfigGenerationStore(root).Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, retry.State);
            Assert.Equal(journalBefore, File.ReadAllBytes(store.JournalPath));
            Assert.Equal(["external-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedRollback_ExternalThirdVersionBeforeReplace_PreservesSceneAndStops()
    {
        var root = CreateTempDirectory();
        var external = JsonSerializer.Serialize(new[] { "external-Automations.json" });
        try
        {
            WriteOldGeneration(root, "old");
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Automations.json", StringComparison.OrdinalIgnoreCase))
                    throw new ConfigGenerationSimulatedCrashException("注入：第二项换新后回滚前进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                // 回滚按旧备份写回：首项 Settings 已回到旧代，在第二项 Automations 替换前出现第三版本。
                if (stage == AtomicWriteStage.BeforeReplace &&
                    path.EndsWith("Automations.json", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(path, external);
                }
            };

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message, StringComparison.Ordinal);
            Assert.Equal(["old-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.Equal(["external-Automations.json"], ReadSaved(Path.Combine(root, "Automations.json")));
            Assert.Equal(["old-Profile.json"], ReadSaved(Path.Combine(root, "Profile.json")));
            Assert.Equal(["old-Components.json"], ReadSaved(Path.Combine(root, "Components.json")));
            Assert.True(File.Exists(store.JournalPath));
            Assert.Contains("\"State\":\"Prepared\"", File.ReadAllText(store.JournalPath), StringComparison.Ordinal);
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var conflict = Assert.Single(Directory.GetFiles(Path.Combine(transaction, "conflicts")));
            Assert.Equal(Encoding.UTF8.GetBytes(external), File.ReadAllBytes(conflict));
            var journalBefore = File.ReadAllBytes(store.JournalPath);
            var retry = new ConfigGenerationStore(root).Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, retry.State);
            Assert.Equal(journalBefore, File.ReadAllBytes(store.JournalPath));
            Assert.Equal(["external-Automations.json"], ReadSaved(Path.Combine(root, "Automations.json")));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedRollback_ExternalChangeBeforeNewTargetDelete_PreservesThirdVersionAndStops()
    {
        var root = CreateTempDirectory();
        var external = JsonSerializer.Serialize(new[] { "external-new-Settings.json" });
        try
        {
            // 首次安装：四项目标原本都不存在；第一项已写成新代后进程消失，Prepared 回滚需要删除这些新建目标。
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Settings.json", StringComparison.OrdinalIgnoreCase))
                    throw new ConfigGenerationSimulatedCrashException("注入：首项新建后进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            Assert.Equal(["new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeDelete &&
                    path.EndsWith("Settings.json", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(path, external);
                }
            };

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Contains("第三版本", recovery.Message, StringComparison.Ordinal);
            Assert.Equal(["external-new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.True(File.Exists(store.JournalPath));
            Assert.Contains("\"State\":\"Prepared\"", File.ReadAllText(store.JournalPath), StringComparison.Ordinal);
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var conflict = Assert.Single(Directory.GetFiles(Path.Combine(transaction, "conflicts")));
            Assert.Equal(Encoding.UTF8.GetBytes(external), File.ReadAllBytes(conflict));
            var journalBefore = File.ReadAllBytes(store.JournalPath);
            var retry = new ConfigGenerationStore(root).Recover();
            Assert.Equal(ConfigGenerationRecoveryState.Failed, retry.State);
            Assert.Equal(journalBefore, File.ReadAllBytes(store.JournalPath));
            Assert.Equal(["external-new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Recover_PreparedRollback_ExternalChangeAfterFinalDeleteCheck_PreservesThirdVersionAndStops()
    {
        var root = CreateTempDirectory();
        var external = JsonSerializer.Serialize(new[] { "external-after-final-check-Settings.json" });
        try
        {
            var store = new ConfigGenerationStore(root);
            ConfigGenerationStore.TestFaultInjector = (point, path) =>
            {
                if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                    path.EndsWith("Settings.json", StringComparison.OrdinalIgnoreCase))
                    throw new ConfigGenerationSimulatedCrashException("注入：首项新建后进程消失");
            };
            Assert.Throws<ConfigGenerationSimulatedCrashException>(() => store.Commit(BuildFiles(root, "new")));
            ConfigGenerationStore.TestFaultInjector = null;
            Assert.Equal(["new-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeDeleteCommit &&
                    path.EndsWith("Settings.json", StringComparison.OrdinalIgnoreCase))
                    File.WriteAllText(path, external);
            };

            var recovery = new ConfigGenerationStore(root).Recover();

            Assert.Equal(ConfigGenerationRecoveryState.Failed, recovery.State);
            Assert.Equal(["external-after-final-check-Settings.json"], ReadSaved(Path.Combine(root, "Settings.json")));
            Assert.True(File.Exists(store.JournalPath));
            Assert.Contains("\"State\":\"Prepared\"", File.ReadAllText(store.JournalPath), StringComparison.Ordinal);
            var transaction = Assert.Single(Directory.GetDirectories(store.TransactionRoot));
            var conflict = Assert.Single(Directory.GetFiles(Path.Combine(transaction, "conflicts")));
            Assert.Equal(Encoding.UTF8.GetBytes(external), File.ReadAllBytes(conflict));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            ConfigGenerationStore.TestFaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void AtomicDeleteIfUnchanged_LockedCommitBlocksExternalWriteAndDeleteThenRemovesOwnedTarget()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = CreateTempDirectory();
        var path = Path.Combine(root, "rollback-target.json");
        var expected = Encoding.UTF8.GetBytes("已核验的新代");
        File.WriteAllBytes(path, expected);
        var attempts = new List<string>();
        AtomicFileWriter.FaultInjector = (stage, target) =>
        {
            if (stage != AtomicWriteStage.DuringDeleteLockedCommit || !string.Equals(target, path, StringComparison.OrdinalIgnoreCase)) return;
            try { File.WriteAllText(path, "外部第三版本"); attempts.Add("write:allowed"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { attempts.Add("write:denied"); }
            try { File.Delete(path); attempts.Add("delete:allowed"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { attempts.Add("delete:denied"); }
        };
        try
        {
            AtomicFileWriter.DeleteIfUnchanged(path, Convert.ToHexString(SHA256.HashData(expected)));

            Assert.Equal(["write:denied", "delete:denied"], attempts);
            Assert.False(File.Exists(path), "提交删除的是已核验的同一文件对象，关闭最后句柄后应移除该目标");
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(root);
        }
    }

    /// <summary>第四项目标已换新后提交失败；随后回退第四项失败，保留 Prepared 日志和三旧一新混合现场。</summary>
    private static ConfigGenerationCommitException FailCommitAndPartialRollback(string root, ConfigGenerationStore store)
    {
        var componentsReplacements = 0;
        AtomicFileWriter.FaultInjector = (stage, path) =>
        {
            if (stage == AtomicWriteStage.BeforeReplace &&
                path.EndsWith("Components.json", StringComparison.OrdinalIgnoreCase) &&
                ++componentsReplacements == 2)
            {
                throw new IOException("注入：回滚第四项写旧代失败");
            }
        };
        ConfigGenerationStore.TestFaultInjector = (point, path) =>
        {
            if (point == ConfigGenerationTestPoint.AfterTargetReplaced &&
                path.EndsWith("Components.json", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("注入：第四项已换新后提交失败");
            }
        };

        var failure = Assert.Throws<ConfigGenerationCommitException>(() => store.Commit(BuildFiles(root, "new")));
        Assert.Equal(2, componentsReplacements);
        return failure;
    }

    private static void WriteOldGeneration(string root, string generation)
    {
        foreach (var name in Names)
            File.WriteAllText(Path.Combine(root, name), JsonSerializer.Serialize(new[] { generation + "-" + name }));
    }

    private static void AssertGeneration(string root, string generation)
    {
        foreach (var name in Names)
            Assert.Equal(new[] { generation + "-" + name }, ReadSaved(Path.Combine(root, name)));
    }

    private static string[] ReadSaved(string path)
    {
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("配置反序列化为空。");
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "p04-generation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTempDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
