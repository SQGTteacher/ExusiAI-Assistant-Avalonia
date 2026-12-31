using System.Text;
using System.Text.Json;
using ClassIsland.Shared.Helpers;

namespace ExusiAI.ClassIsland.Tests;

public sealed class ConfigureFileHelperAtomicTests
{
    [Fact]
    public void SaveConfig_ReplacesAtomicallyAndKeepsPreviousReadableBackup()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            Assert.False(File.Exists(path + ".bak"));
            var oldBytes = File.ReadAllBytes(path);

            ConfigureFileHelper.SaveConfig(path, new[] { "new", "value" });

            Assert.Equal(new[] { "new", "value" }, ReadSaved(path));
            Assert.Equal(new[] { "old" }, ReadSaved(path + ".bak"));
            Assert.NotEqual(oldBytes, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void WriteAllBytes_PreservesBomMarkedUtf16BackupAndArbitraryBytesWithoutTranscoding()
    {
        var directory = CreateTempDirectory();
        try
        {
            var oldPayload = new UnicodeEncoding(bigEndian: false, byteOrderMark: true).GetPreamble()
                .Concat(Encoding.Unicode.GetBytes(JsonSerializer.Serialize(new[] { "old-utf16" }))).ToArray();
            var newPayload = new UnicodeEncoding(bigEndian: false, byteOrderMark: true).GetPreamble()
                .Concat(Encoding.Unicode.GetBytes(JsonSerializer.Serialize(new[] { "new-utf16" }))).ToArray();
            var path = Path.Combine(directory, "Settings.json");

            AtomicFileWriter.WriteAllBytes(path, oldPayload, createBackup: false);
            AtomicFileWriter.WriteAllBytes(path, newPayload, createBackup: true);

            Assert.Equal(newPayload, File.ReadAllBytes(path));
            Assert.Equal(oldPayload, File.ReadAllBytes(path + ".bak"));
            Assert.Equal(new[] { "new-utf16" }, ReadSaved(path));
            Assert.Equal(new[] { "old-utf16" }, ReadSaved(path + ".bak"));

            var arbitrary = new byte[] { 0xFF, 0xFE, 0x00, 0x80, 0x7B, 0xFF, 0x0A };
            var arbitraryPath = Path.Combine(directory, "opaque.bin");
            AtomicFileWriter.WriteAllBytes(arbitraryPath, arbitrary, createBackup: false);
            Assert.Equal(arbitrary, File.ReadAllBytes(arbitraryPath));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    public static IEnumerable<object[]> WriteFaultStages()
    {
        yield return new object[] { (int)AtomicWriteStage.BeforeWrite };
        yield return new object[] { (int)AtomicWriteStage.AfterWriteBeforeWriterFlush };
        yield return new object[] { (int)AtomicWriteStage.AfterWriterFlush };
        yield return new object[] { (int)AtomicWriteStage.AfterFileFlush };
        yield return new object[] { (int)AtomicWriteStage.AfterCloseBeforeVerify };
        yield return new object[] { (int)AtomicWriteStage.AfterVerifyBeforeReplace };
        yield return new object[] { (int)AtomicWriteStage.BeforeReplace };
    }

    [Theory]
    [MemberData(nameof(WriteFaultStages))]
    public void SaveConfig_AnyStageFailure_LeavesTargetAndBackupBytesUntouched(int injectedStageValue)
    {
        var injectedStage = (AtomicWriteStage)injectedStageValue;
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            ConfigureFileHelper.SaveConfig(path, new[] { "previous" });
            var targetBytes = File.ReadAllBytes(path);
            var backupBytes = File.ReadAllBytes(path + ".bak");

            AtomicFileWriter.FaultInjector = (stage, _) =>
            {
                if (stage == injectedStage)
                    throw new IOException("注入阶段失败：" + stage);
            };
            try
            {
                var exception = Record.Exception(() => ConfigureFileHelper.SaveConfig(path, new[] { "candidate" }));
                Assert.NotNull(exception);
                Assert.True(exception is IOException, exception?.ToString());
            }
            finally
            {
                AtomicFileWriter.FaultInjector = null;
            }

            Assert.Equal(targetBytes, File.ReadAllBytes(path));
            Assert.Equal(backupBytes, File.ReadAllBytes(path + ".bak"));
            Assert.Equal(new[] { "previous" }, ReadSaved(path));
            Assert.Empty(Directory.GetFiles(directory, Path.GetFileName(path) + "*.tmp"));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SaveConfig_TruncatedTempFile_FailsVerificationAndKeepsTarget()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            var oldBytes = File.ReadAllBytes(path);

            AtomicFileWriter.FaultInjector = (stage, tempPath) =>
            {
                if (stage == AtomicWriteStage.AfterCloseBeforeVerify)
                    File.WriteAllBytes(tempPath, Array.Empty<byte>());
            };
            try
            {
                var exception = Record.Exception(() => ConfigureFileHelper.SaveConfig(path, new[] { "new-content" }));
                Assert.IsAssignableFrom<IOException>(exception);
            }
            finally
            {
                AtomicFileWriter.FaultInjector = null;
            }

            Assert.Equal(oldBytes, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SaveConfig_SerializationFailure_DoesNotTouchExistingFile()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            var oldBytes = File.ReadAllBytes(path);

            var exception = Record.Exception(() => ConfigureFileHelper.SaveConfig(path, new ThrowingSettings()));

            Assert.NotNull(exception);
            Assert.Equal(oldBytes, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SaveConfig_ReadOnlyTarget_FailsWithoutChangingBytes()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "Settings.json");
        try
        {
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            var oldBytes = File.ReadAllBytes(path);
            File.SetAttributes(path, FileAttributes.ReadOnly);

            var exception = Record.Exception(() => ConfigureFileHelper.SaveConfig(path, new[] { "new" }));

            Assert.NotNull(exception);
            Assert.True(exception is IOException or UnauthorizedAccessException, exception?.ToString());
            Assert.Equal(oldBytes, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            if (File.Exists(path))
                File.SetAttributes(path, FileAttributes.Normal);
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SaveConfig_DoesNotLetCorruptPrimaryOverwriteLastReadableBackup()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            var backup = path + ".bak";
            File.WriteAllText(path, "{broken json");
            File.WriteAllText(backup, JsonSerializer.Serialize(new[] { "last-readable" }));
            var backupBytes = File.ReadAllBytes(backup);

            ConfigureFileHelper.SaveConfig(path, new[] { "candidate" });

            Assert.Equal(new[] { "candidate" }, ReadSaved(path));
            Assert.Equal(backupBytes, File.ReadAllBytes(backup));
            Assert.Equal(new[] { "last-readable" }, ReadSaved(backup));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task SaveConfig_TwoConcurrentWriters_AlwaysLeaveCompleteValidJson()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "seed" });
            var tasks = Enumerable.Range(0, 2).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < 15; i++)
                    ConfigureFileHelper.SaveConfig(path, new[] { "w" + worker + "-" + i, new string((char)('a' + worker), 4096) });
            })).ToArray();

            await Task.WhenAll(tasks);

            var final = ReadSaved(path);
            Assert.Equal(2, final.Length);
            Assert.Equal(4096, final[1].Length);
            Assert.Equal(final[1], new string(final[1][0], final[1].Length));
            if (File.Exists(path + ".bak"))
            {
                var backup = ReadSaved(path + ".bak");
                Assert.Equal(2, backup.Length);
                Assert.Equal(backup[1], new string(backup[1][0], backup[1].Length));
            }
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void LoadConfig_MissingPrimaryWithValidBackup_RestoresBothByteForByte()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            var backup = path + ".bak";
            File.WriteAllText(backup, JsonSerializer.Serialize(new[] { "from-backup" }));
            var backupBytes = File.ReadAllBytes(backup);

            var loaded = ConfigureFileHelper.LoadConfig<string[]>(path);

            Assert.Equal(new[] { "from-backup" }, loaded);
            Assert.Equal(backupBytes, File.ReadAllBytes(path));
            Assert.Equal(backupBytes, File.ReadAllBytes(backup));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void LoadConfig_TruncatedPrimaryWithValidBackup_AtomicallyRestoresPrimary()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            var backup = path + ".bak";
            File.WriteAllText(path, "{\"broken\":");
            File.WriteAllText(backup, JsonSerializer.Serialize(new[] { "ok-backup" }));
            var backupBytes = File.ReadAllBytes(backup);

            var loaded = ConfigureFileHelper.LoadConfig<string[]>(path);

            Assert.Equal(new[] { "ok-backup" }, loaded);
            Assert.Equal(backupBytes, File.ReadAllBytes(path));
            Assert.Equal(backupBytes, File.ReadAllBytes(backup));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void LoadConfig_CorruptPrimaryAndBackup_DoesNotOverwriteEitherFile()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            var backup = path + ".bak";
            File.WriteAllText(path, "{broken-primary");
            File.WriteAllText(backup, "not-json-backup");
            var primaryBytes = File.ReadAllBytes(path);
            var backupBytes = File.ReadAllBytes(backup);

            var loaded = ConfigureFileHelper.LoadConfig<SampleConfig>(path);

            Assert.NotNull(loaded);
            Assert.Equal(primaryBytes, File.ReadAllBytes(path));
            Assert.Equal(backupBytes, File.ReadAllBytes(backup));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void FrozenPathRejectsWriteWithTypedExceptionWhileUnrelatedPathStillWrites()
    {
        var directory = CreateTempDirectory();
        try
        {
            var frozen = Path.Combine(directory, "Settings.json");
            var other = Path.Combine(directory, "Other.json");
            ConfigureFileHelper.SaveConfig(frozen, new[] { "old-frozen" });
            ConfigureFileHelper.SaveConfig(other, new[] { "old-other" });

            using (ConfigureFileHelper.FreezeWrites(new[] { frozen }))
            {
                var rejected = Assert.Throws<ConfigureFileHelper.ConfigWriteFrozenException>(
                    () => ConfigureFileHelper.SaveConfig(frozen, new[] { "should-not-write" }));
                Assert.Equal(Path.GetFullPath(frozen), rejected.ConfigPath);
                Assert.Contains("未保存", rejected.Message, StringComparison.Ordinal);
                ConfigureFileHelper.SaveConfig(other, new[] { "new-other" });
            }

            Assert.Equal(new[] { "old-frozen" }, ReadSaved(frozen));
            Assert.Equal(new[] { "new-other" }, ReadSaved(other));
            ConfigureFileHelper.SaveConfig(frozen, new[] { "after-release" });
            Assert.Equal(new[] { "after-release" }, ReadSaved(frozen));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task GenerationCommit_WaitsForWriterAlreadyInFlight_ThenPublishesWholeNewGeneration()
    {
        var directory = CreateTempDirectory();
        var names = new[] { "Settings.json", "Automations.json", "Profile.json", "Components.json" };
        using var writerEntered = new ManualResetEventSlim(false);
        using var releaseWriter = new ManualResetEventSlim(false);
        try
        {
            foreach (var name in names)
                ConfigureFileHelper.SaveConfig(Path.Combine(directory, name), new[] { "old-" + name });
            var settings = Path.Combine(directory, "Settings.json");
            var hooked = 0;
            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeWrite && path.Contains("Settings.json.", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Exchange(ref hooked, 1) == 0)
                {
                    writerEntered.Set();
                    Assert.True(releaseWriter.Wait(TimeSpan.FromSeconds(15)));
                }
            };

            // 普通写者已通过冻结检查并持有写入许可，在真正落盘前被测试屏障暂停。
            var writer = Task.Run(() => ConfigureFileHelper.SaveConfig(settings, new[] { "late-auto-save-whole-settings" }));
            Assert.True(writerEntered.Wait(TimeSpan.FromSeconds(15)));

            var store = new ConfigGenerationStore(directory);
            var files = names.Select(name => new ConfigGenerationFile(
                Path.Combine(directory, name),
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { "new-" + name })))).ToList();
            var commit = Task.Run(() => store.Commit(files));

            // 整代冻结必须等待已开始的写者排空；在写者释放前提交不能越过冻结发布新代。
            var early = await Task.WhenAny(commit, Task.Delay(400));
            Assert.False(ReferenceEquals(early, commit),
                commit.IsFaulted ? commit.Exception!.ToString() : "提交未等在途写者");
            releaseWriter.Set();
            await writer.WaitAsync(TimeSpan.FromSeconds(15));
            var result = await commit.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(result.Committed);
            Assert.False(result.CleanupPending);
            foreach (var name in names)
                Assert.Equal(new[] { "new-" + name }, ReadSaved(Path.Combine(directory, name)));
            Assert.Equal(new[] { "new-Settings.json" }, ReadSaved(settings));
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            releaseWriter.Set();
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void FrozenLoads_ParseReadOnlyButDeferAllThreeAutomaticRepairWritesUntilRelease()
    {
        var directory = CreateTempDirectory();
        try
        {
            var missing = Path.Combine(directory, "Missing.json");
            var missingBackup = missing + ".bak";
            var missingBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { "backup-value" }));
            File.WriteAllBytes(missingBackup, missingBytes);

            var corrupt = Path.Combine(directory, "Corrupt.json");
            var corruptBackup = corrupt + ".bak";
            File.WriteAllText(corrupt, "{broken");
            var corruptBackupBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { "valid-backup" }));
            File.WriteAllBytes(corruptBackup, corruptBackupBytes);

            var healthy = Path.Combine(directory, "Healthy.json");
            var healthyBackup = healthy + ".bak";
            ConfigureFileHelper.SaveConfig(healthy, new[] { "seed" });
            ConfigureFileHelper.SaveConfig(healthy, new[] { "newer-primary" });
            var staleBackupBytes = File.ReadAllBytes(healthyBackup);
            var healthyBytes = File.ReadAllBytes(healthy);

            using (ConfigureFileHelper.FreezeWrites(new[] { missing, corrupt, healthy }))
            {
                Assert.Equal(new[] { "backup-value" }, ConfigureFileHelper.LoadConfig<string[]>(missing));
                Assert.Equal(new[] { "valid-backup" }, ConfigureFileHelper.LoadConfig<string[]>(corrupt));
                Assert.Equal(new[] { "newer-primary" }, ConfigureFileHelper.LoadConfig<string[]>(healthy));
                Assert.False(File.Exists(missing));
                Assert.Equal(missingBytes, File.ReadAllBytes(missingBackup));
                Assert.Equal("{broken", File.ReadAllText(corrupt));
                Assert.Equal(corruptBackupBytes, File.ReadAllBytes(corruptBackup));
                Assert.Equal(healthyBytes, File.ReadAllBytes(healthy));
                Assert.Equal(staleBackupBytes, File.ReadAllBytes(healthyBackup));
            }

            Assert.Equal(new[] { "backup-value" }, ConfigureFileHelper.LoadConfig<string[]>(missing));
            Assert.Equal(missingBytes, File.ReadAllBytes(missing));
            Assert.Equal(new[] { "valid-backup" }, ConfigureFileHelper.LoadConfig<string[]>(corrupt));
            Assert.Equal(corruptBackupBytes, File.ReadAllBytes(corrupt));
            Assert.Equal(new[] { "newer-primary" }, ConfigureFileHelper.LoadConfig<string[]>(healthy));
            Assert.Equal(healthyBytes, File.ReadAllBytes(healthyBackup));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task GenerationCommit_WaitsForRepairAlreadyInFlight_ThenPublishesNewGenerationWithoutOldRepairWinning()
    {
        var directory = CreateTempDirectory();
        using var repairEntered = new ManualResetEventSlim(false);
        using var releaseRepair = new ManualResetEventSlim(false);
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            var backup = path + ".bak";
            File.WriteAllText(path, "{broken-primary");
            File.WriteAllText(backup, JsonSerializer.Serialize(new[] { "recoverable-old" }));
            var hooked = 0;
            AtomicFileWriter.FaultInjector = (stage, tempPath) =>
            {
                if (stage == AtomicWriteStage.BeforeWrite && tempPath.Contains("Settings.json.", StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Exchange(ref hooked, 1) == 0)
                {
                    repairEntered.Set();
                    Assert.True(releaseRepair.Wait(TimeSpan.FromSeconds(15)));
                }
            };
            var loading = Task.Run(() => ConfigureFileHelper.LoadConfig<string[]>(path));
            Assert.True(repairEntered.Wait(TimeSpan.FromSeconds(15)));
            var store = new ConfigGenerationStore(directory);
            var files = new List<ConfigGenerationFile>
            {
                new(path, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { "committed-new" })))
            };
            var commit = Task.Run(() => store.Commit(files));
            var early = await Task.WhenAny(commit, Task.Delay(400));
            Assert.False(ReferenceEquals(early, commit), commit.IsFaulted ? commit.Exception!.ToString() : "冻结未等待在途读取修复");
            releaseRepair.Set();
            var loaded = await loading.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(new[] { "recoverable-old" }, loaded);
            var result = await commit.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(result.Committed);
            Assert.False(result.CleanupPending);
            Assert.Equal(new[] { "committed-new" }, ReadSaved(path));
            Assert.False(File.Exists(store.JournalPath));
        }
        finally
        {
            releaseRepair.Set();
            AtomicFileWriter.FaultInjector = null;
            DeleteTempDirectory(directory);
        }
    }

    private static string[] ReadSaved(string path)
    {
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("配置反序列化为空。");
    }

    [Fact]
    public async Task AsyncFreeze_DoesNotBlockCaller_WaitsForInFlightWriter_ThenBlocksNewWritesUntilDisposed()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            AtomicFileWriter.FaultInjector = (stage, _) =>
            {
                if (stage == AtomicWriteStage.BeforeWrite)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                }
            };
            var writer = Task.Run(() => ConfigureFileHelper.SaveConfig(path, new[] { "in-flight" }));
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                var freezeTask = ConfigureFileHelper.FreezeWritesAsync(new[] { path });
                await Task.Delay(80);
                Assert.False(freezeTask.IsCompleted);
                // 已登记冻结，后来写者在取得许可处立即失败，绝不再进入阻塞写者。
                Assert.Throws<ConfigureFileHelper.ConfigWriteFrozenException>(() => ConfigureFileHelper.SaveConfig(path, new[] { "must-not-enter" }));
                release.Set();
                await writer.WaitAsync(TimeSpan.FromSeconds(5));
                using var token = await freezeTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(new[] { "in-flight" }, ReadSaved(path));
                Assert.Throws<ConfigureFileHelper.ConfigWriteFrozenException>(() => ConfigureFileHelper.SaveConfig(path, new[] { "frozen" }));
            }
            finally { release.Set(); AtomicFileWriter.FaultInjector = null; }
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
            using (var token = await ConfigureFileHelper.FreezeWritesAsync(new[] { path }))
            {
                Assert.True(ConfigureFileHelper.IsWriteFrozen(path));
            }
            Assert.False(ConfigureFileHelper.IsWriteFrozen(path));
            ConfigureFileHelper.SaveConfig(path, new[] { "after-release" });
            Assert.Equal(new[] { "after-release" }, ReadSaved(path));
        }
        finally { AtomicFileWriter.FaultInjector = null; DeleteTempDirectory(directory); }
    }

    [Fact]
    public async Task AsyncFreeze_CancellationWhileWriterInFlight_RemovesOwnFrozenCountAndDoesNotCancelWriter()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "Settings.json");
            ConfigureFileHelper.SaveConfig(path, new[] { "old" });
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            AtomicFileWriter.FaultInjector = (stage, _) =>
            {
                if (stage == AtomicWriteStage.BeforeWrite)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                }
            };
            var writer = Task.Run(() => ConfigureFileHelper.SaveConfig(path, new[] { "in-flight-cancel" }));
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                using var cancellation = new CancellationTokenSource();
                var freezing = ConfigureFileHelper.FreezeWritesAsync(new[] { path }, cancellation.Token);
                await Task.Delay(50);
                Assert.True(ConfigureFileHelper.IsWriteFrozen(path));
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => freezing.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(ConfigureFileHelper.IsWriteFrozen(path));
                release.Set();
                await writer.WaitAsync(TimeSpan.FromSeconds(5));
                ConfigureFileHelper.SaveConfig(path, new[] { "writer-survived-cancel" });
                Assert.Equal(new[] { "writer-survived-cancel" }, ReadSaved(path));
            }
            finally { release.Set(); AtomicFileWriter.FaultInjector = null; }
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { AtomicFileWriter.FaultInjector = null; DeleteTempDirectory(directory); }
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "p04-atomic-" + Guid.NewGuid().ToString("N"));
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

    private sealed class ThrowingSettings
    {
        public string Bad => throw new InvalidOperationException("注入的序列化失败");
    }

    private sealed class SampleConfig
    {
        public string[] Values { get; set; } = [];
    }
}
