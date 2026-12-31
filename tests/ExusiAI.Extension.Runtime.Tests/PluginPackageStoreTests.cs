using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class PluginPackageStoreTests
{
    private const string Id = "example.demo";

    private const string Manifest = """
    {
      "schemaVersion": 1,
      "id": "example.demo",
      "type": "plugin",
      "name": "Demo",
      "version": "1.0.0",
      "apiVersion": "1",
      "publisher": "Tests",
      "minimumHostVersion": "0.2.0-preview.4",
      "entryPoint": { "assembly": "Demo.dll", "type": "Demo.Plugin" },
      "permissions": []
    }
    """;

    [Fact]
    public void StageInstallsReplacesExportsAndReimportsWithRootLayout()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("plugin.zip");
        WriteZip(zip, ("demo/package.json", Manifest), ("demo/Demo.dll", "binary"), ("demo/data.txt", "v1"));

        var staged = store.Stage(zip, root.Packages, root.Transactions);
        Assert.Equal(Id, staged.Id);
        Assert.Equal("Demo", staged.DisplayName);
        Assert.Equal("1.0.0", staged.Version);
        Assert.False(staged.StagingDirectory.StartsWith(root.Packages, StringComparison.OrdinalIgnoreCase), "staging 必须在 packages 根之外");
        Assert.False(Directory.Exists(Path.Combine(root.Packages, Id)));

        var installed = store.CommitInstall(staged, root.Packages, root.Transactions);
        Assert.False(installed.Replaced);
        Assert.False(installed.CleanupPending);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(root.Packages, Id, "data.txt")));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.Equal(new[] { Path.Combine(root.Packages, Id) }, Directory.GetDirectories(root.Packages));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));

        // 旧宿主导出格式是根级 package.json；新导出必须保持这一布局并能被自己重新导入。
        var exported = root.File("exported.zip");
        var receipt = store.Export(Path.Combine(root.Packages, Id), exported);
        Assert.True(receipt.Bytes > 0);
        using (var archive = ZipFile.OpenRead(exported))
        {
            Assert.Contains(archive.Entries, entry => entry.FullName == "package.json");
            Assert.Contains(archive.Entries, entry => entry.FullName == "Demo.dll");
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName == Id + "/package.json");
        }

        var roundTrip = store.Stage(exported, Path.Combine(root.Path, "packages2"), Path.Combine(root.Path, "txn2"));
        Assert.Equal(Id, roundTrip.Id);
        store.Discard(roundTrip);

        var zip2 = root.File("plugin2.zip");
        WriteZip(zip2, ("package.json", Manifest), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged2 = store.Stage(zip2, root.Packages, root.Transactions);
        var replaced = store.CommitInstall(staged2, root.Packages, root.Transactions, Path.Combine(root.Packages, Id));
        Assert.True(replaced.Replaced);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(root.Packages, Id, "data.txt")));
        Assert.False(Directory.Exists(staged2.WorkspaceDirectory));
        Assert.DoesNotContain(Directory.GetDirectories(root.Packages), directory => Path.GetFileName(directory).StartsWith("backup-", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
    }

    [Fact]
    public void StageRejectsMissingAmbiguousIncompatibleOversizedAndTraversalArchives()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var missing = root.File("missing.zip");
        WriteZip(missing, ("demo/readme.txt", "x"));
        Assert.Equal(PackageTransactionError.MissingManifest, Assert.Throws<PackageTransactionException>(() => store.Stage(missing, root.Packages, root.Transactions)).Code);

        var ambiguous = root.File("ambiguous.zip");
        WriteZip(ambiguous, ("package.json", Manifest), ("nested/package.json", Manifest), ("Demo.dll", "binary"));
        Assert.Equal(PackageTransactionError.AmbiguousManifest, Assert.Throws<PackageTransactionException>(() => store.Stage(ambiguous, root.Packages, root.Transactions)).Code);

        var incompatible = root.File("incompatible.zip");
        WriteZip(incompatible, ("package.json", Manifest.Replace("0.2.0-preview.4", "99.0.0", StringComparison.Ordinal)), ("Demo.dll", "binary"));
        Assert.Equal(PackageTransactionError.HostIncompatible, Assert.Throws<PackageTransactionException>(() => store.Stage(incompatible, root.Packages, root.Transactions)).Code);

        var missingAssembly = root.File("missing-assembly.zip");
        WriteZip(missingAssembly, ("package.json", Manifest));
        Assert.Equal(PackageTransactionError.MissingEntryAssembly, Assert.Throws<PackageTransactionException>(() => store.Stage(missingAssembly, root.Packages, root.Transactions)).Code);

        var traversal = root.File("traversal.zip");
        WriteZip(traversal, ("../outside.txt", "unsafe"), ("package.json", Manifest), ("Demo.dll", "binary"));
        Assert.Equal(PackageTransactionError.InvalidArchive, Assert.Throws<PackageTransactionException>(() => store.Stage(traversal, root.Packages, root.Transactions)).Code);
        Assert.False(File.Exists(Path.Combine(root.Path, "outside.txt")));

        var tooMany = root.File("too-many.zip");
        using (var archive = ZipFile.Open(tooMany, ZipArchiveMode.Create))
        {
            for (var index = 0; index < PluginPackageStore.MaximumEntries + 1; index++)
                archive.CreateEntry("f" + index + ".txt");
        }

        Assert.Equal(PackageTransactionError.InvalidArchive, Assert.Throws<PackageTransactionException>(() => store.Stage(tooMany, root.Packages, root.Transactions)).Code);
        Assert.False(Directory.Exists(root.Packages));
        Assert.Empty(Directory.Exists(root.Transactions) ? Directory.GetDirectories(root.Transactions) : Array.Empty<string>());
    }

    [Fact]
    public void ReplaceMoveFailureRestoresOldDirectoryAndBackupMoveFailureChangesNothing()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("plugin.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary"), ("data.txt", "old"));
        store.CommitInstall(store.Stage(zip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var packageDir = Path.Combine(root.Packages, Id);
        var oldBytes = File.ReadAllBytes(Path.Combine(packageDir, "data.txt"));

        var zip2 = root.File("plugin2.zip");
        WriteZip(zip2, ("package.json", Manifest), ("Demo.dll", "binary2"), ("data.txt", "new"));
        var staged = store.Stage(zip2, root.Packages, root.Transactions);

        var hooks = new PluginPackageStoreHooks();
        var calls = 0;
        hooks.MoveDirectory = (source, destination) =>
        {
            calls++;
            // 第 1 次是旧目录改名为备份；第 2 次移入新版本时模拟共享冲突，第 3 次是回滚。
            if (calls == 2)
                throw new IOException("simulated sharing violation", unchecked((int)0x80070020));
            Directory.Move(source, destination);
        };
        var failing = new PluginPackageStore(null, null, hooks);
        var exception = Assert.Throws<PackageTransactionException>(() => failing.CommitInstall(staged, root.Packages, root.Transactions, packageDir));
        Assert.Equal(PackageTransactionError.Locked, exception.Code);
        Assert.Equal(3, calls);
        Assert.Equal(oldBytes, File.ReadAllBytes(Path.Combine(packageDir, "data.txt")));
        store.Discard(staged);
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.DoesNotContain(Directory.GetDirectories(root.Transactions), directory => Path.GetFileName(directory).StartsWith("backup-", StringComparison.Ordinal));

        // 旧目录还没移走就失败：journal/staging 清掉，旧版本逐字节不变。
        var zip3 = root.File("plugin3.zip");
        WriteZip(zip3, ("package.json", Manifest), ("Demo.dll", "binary3"), ("data.txt", "new3"));
        var staged3 = store.Stage(zip3, root.Packages, root.Transactions);
        var backupFailureHooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new IOException("simulated lock", unchecked((int)0x80070020)),
        };
        var backupFailing = new PluginPackageStore(null, null, backupFailureHooks);
        var backupException = Assert.Throws<PackageTransactionException>(() => backupFailing.CommitInstall(staged3, root.Packages, root.Transactions, packageDir));
        Assert.Equal(PackageTransactionError.Locked, backupException.Code);
        Assert.Equal(oldBytes, File.ReadAllBytes(Path.Combine(packageDir, "data.txt")));
        Assert.True(Directory.Exists(staged3.WorkspaceDirectory));
        store.Discard(staged3);
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
    }

    [Fact]
    public void FailedRollbackKeepsJournalAndRecoverRestoresOldPackage()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("plugin.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary"), ("data.txt", "old"));
        store.CommitInstall(store.Stage(zip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var packageDir = Path.Combine(root.Packages, Id);

        var zip2 = root.File("plugin2.zip");
        WriteZip(zip2, ("package.json", Manifest), ("Demo.dll", "binary2"), ("data.txt", "new"));
        var staged = store.Stage(zip2, root.Packages, root.Transactions);
        var hooks = new PluginPackageStoreHooks();
        var calls = 0;
        hooks.MoveDirectory = (source, destination) =>
        {
            calls++;
            if (calls is 2 or 3)
                throw new IOException("simulated persistent lock", unchecked((int)0x80070020));
            Directory.Move(source, destination);
        };
        var failing = new PluginPackageStore(null, null, hooks);
        var exception = Assert.Throws<PackageTransactionException>(() => failing.CommitInstall(staged, root.Packages, root.Transactions, packageDir));
        Assert.Equal(PackageTransactionError.InvalidState, exception.Code);
        Assert.False(Directory.Exists(packageDir));
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.Contains(Directory.GetDirectories(root.Transactions), directory => Path.GetFileName(directory).StartsWith("backup-", StringComparison.Ordinal));

        var report = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.RolledBack);
        Assert.Empty(report.Recovered);
        Assert.Equal("old", File.ReadAllText(Path.Combine(packageDir, "data.txt")));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.Empty(Directory.GetDirectories(root.Transactions));
    }

    [Fact]
    public void RecoverCleansCommittedBackupAndUncommittedStagingWithoutLosingOldVersion()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var packageDir = Path.Combine(root.Packages, Id);
        Directory.CreateDirectory(root.Transactions);
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(packageDir, "data.txt"), "new");
        var backup = Path.Combine(root.Transactions, "backup-old");
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "data.txt"), "old");
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            StagingDirectory = Path.Combine(root.Transactions, "stage-gone", "demo"),
            WorkspaceDirectory = Path.Combine(root.Transactions, "stage-gone"),
            Destination = packageDir,
            PreviousRoot = packageDir,
            BackupDirectory = backup,
            HadExisting = true,
        });
        var committed = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(committed.Errors);
        Assert.NotEmpty(committed.Recovered);
        Assert.Equal("new", File.ReadAllText(Path.Combine(packageDir, "data.txt")));
        Assert.False(Directory.Exists(backup));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));

        // 事务只写了 journal、旧目录尚未改名：恢复只丢 staging，旧版本必须原样。
        File.WriteAllText(Path.Combine(packageDir, "data.txt"), "old");
        var liveStaging = Path.Combine(root.Transactions, "stage-live", "demo");
        Directory.CreateDirectory(liveStaging);
        File.WriteAllText(Path.Combine(liveStaging, "data.txt"), "new");
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            StagingDirectory = liveStaging,
            WorkspaceDirectory = Path.GetDirectoryName(liveStaging)!,
            Destination = packageDir,
            PreviousRoot = packageDir,
            BackupDirectory = Path.Combine(root.Transactions, "backup-never"),
            HadExisting = true,
        });
        var uncommitted = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(uncommitted.Errors);
        Assert.NotEmpty(uncommitted.Cleaned);
        Assert.Equal("old", File.ReadAllText(Path.Combine(packageDir, "data.txt")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(liveStaging)!));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
    }

    [Fact]
    public void UninstallMovesToTrashAndLockedMoveLeavesPackageIntact()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("plugin.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary"), ("data.txt", "old"));
        store.CommitInstall(store.Stage(zip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var packageDir = Path.Combine(root.Packages, Id);
        var before = Directory.GetFiles(packageDir, "*", SearchOption.AllDirectories).OrderBy(path => path).Select(path => Path.GetRelativePath(packageDir, path) + ":" + File.ReadAllText(path)).ToArray();

        var lockedStore = new PluginPackageStore(null, null, new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new IOException("simulated lock", unchecked((int)0x80070020)),
        });
        var locked = Assert.Throws<PackageTransactionException>(() => lockedStore.Uninstall(Id, packageDir, root.Packages, root.Transactions));
        Assert.Equal(PackageTransactionError.Locked, locked.Code);
        var after = Directory.GetFiles(packageDir, "*", SearchOption.AllDirectories).OrderBy(path => path).Select(path => Path.GetRelativePath(packageDir, path) + ":" + File.ReadAllText(path)).ToArray();
        Assert.Equal(before, after);
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.Empty(Directory.GetDirectories(root.Transactions));

        var receipt = store.Uninstall(Id, packageDir, root.Packages, root.Transactions);
        Assert.False(receipt.CleanupPending);
        Assert.False(Directory.Exists(packageDir));
        Assert.Empty(Directory.GetFileSystemEntries(root.Packages));
        Assert.Empty(Directory.GetFileSystemEntries(root.Transactions));
        Assert.Equal(PackageTransactionError.NotFound, Assert.Throws<PackageTransactionException>(() => store.Uninstall(Id, packageDir, root.Packages, root.Transactions)).Code);
    }

    [Fact]
    public void ExportFailurePreservesExistingDestinationAndLeavesNoTemporaryFile()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("plugin.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary"));
        store.CommitInstall(store.Stage(zip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var packageDir = Path.Combine(root.Packages, Id);
        var destination = root.File("export.zip");
        File.WriteAllText(destination, "OLD-EXPORT");

        var failing = new PluginPackageStore(null, null, new PluginPackageStoreHooks
        {
            MoveFileOverwrite = (_, _) => throw new IOException("simulated lock", unchecked((int)0x80070020)),
        });
        var exception = Assert.Throws<PackageTransactionException>(() => failing.Export(packageDir, destination));
        Assert.Equal(PackageTransactionError.Locked, exception.Code);
        Assert.Equal("OLD-EXPORT", File.ReadAllText(destination));
        Assert.Empty(Directory.GetFiles(root.Path, "export.zip.tmp-*"));

        var exported = store.Export(packageDir, destination);
        Assert.True(exported.Bytes > 0);
        using var archive = ZipFile.OpenRead(destination);
        Assert.Contains(archive.Entries, entry => entry.FullName == "package.json");
        Assert.Empty(Directory.GetFiles(root.Path, "export.zip.tmp-*"));
    }

    [Fact]
    public void RecoverPromotesOrQuarantinesLegacyStagingDirectoriesBeforeDiscovery()
    {
        using var root = new TempRoot();
        var store = NewStore();

        // 旧 ImportCore 崩溃后只剩 staging：校验通过则恢复为正式包。
        var orphan = root.Dir(Path.Combine("packages", Id + ".staging-abc123"));
        WriteZipToDirectory(orphan);
        var promoted = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(promoted.Errors);
        Assert.NotEmpty(promoted.Recovered);
        Assert.False(Directory.Exists(orphan));
        Assert.True(File.Exists(Path.Combine(root.Packages, Id, "package.json")));
        Assert.DoesNotContain(Directory.GetDirectories(root.Packages), directory => Path.GetFileName(directory).Contains(".staging-", StringComparison.OrdinalIgnoreCase));

        // 正式目录本身完整且包含自己的文件：不能贸然用 staging 覆盖，只把 staging 移出发现根保留。
        var target = Path.Combine(root.Packages, Id);
        File.WriteAllText(Path.Combine(target, "old-only.txt"), "old");
        var leftover = root.Dir(Path.Combine("packages", Id + ".staging-def456"));
        WriteZipToDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "new-only.txt"), "new");
        var kept = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(kept.Errors);
        Assert.NotEmpty(kept.Quarantined);
        Assert.True(File.Exists(Path.Combine(target, "old-only.txt")));
        Assert.False(Directory.Exists(leftover));
        Assert.Contains(Directory.GetDirectories(root.Transactions), directory => Path.GetFileName(directory).StartsWith("quarantine-legacy-", StringComparison.Ordinal));

        // 不完整 staging 永远不能被发现器当正式插件；移入隔离区，不删除。
        var broken = root.Dir(Path.Combine("packages", "broken.demo.staging-0a1b2c"));
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "package.json"), Manifest.Replace("example.demo", "broken.demo", StringComparison.Ordinal));
        var quarantined = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(quarantined.Errors);
        Assert.NotEmpty(quarantined.Quarantined);
        Assert.False(Directory.Exists(broken));
        Assert.False(Directory.Exists(Path.Combine(root.Packages, "broken.demo")));
        Assert.Contains(Directory.GetDirectories(root.Transactions), directory => Path.GetFileName(directory).StartsWith("quarantine-legacy-", StringComparison.Ordinal));
        Assert.DoesNotContain(Directory.GetDirectories(root.Packages), directory => Path.GetFileName(directory).Contains(".staging-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RecoveryRejectsJournalPathsOutsideExpectedRootsWithoutTouchingPackages()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var packageDir = root.Dir(Path.Combine("packages", Id));
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(packageDir, "data.txt"), "keep");
        var outside = root.Dir("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "data.txt"), "do-not-delete");
        Directory.CreateDirectory(root.Transactions);
        WriteJournal(root.Transactions, new
        {
            Operation = "uninstall",
            PackageId = Id,
            PackageRoot = outside,
            TrashDirectory = Path.Combine(root.Transactions, "trash-x"),
        });
        var report = store.Recover(root.Packages, root.Transactions);
        Assert.NotEmpty(report.Errors);
        Assert.Equal("do-not-delete", File.ReadAllText(Path.Combine(outside, "data.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(packageDir, "data.txt")));
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
    }

    [Fact]
    public void RecoveryOfThreeWayInstallConflictPreservesEveryCopyAcrossRepeatedRuns()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var destination = root.Dir(Path.Combine("packages", Id));
        var backup = Path.Combine(root.Transactions, "backup-old");
        var workspace = Path.Combine(root.Transactions, "stage-work");
        var staging = Path.Combine(workspace, "candidate");
        foreach (var directory in new[] { destination, backup, staging })
        {
            WriteZipToDirectory(directory);
        }
        File.WriteAllText(Path.Combine(destination, "destination-marker.txt"), "new-destination");
        File.WriteAllText(Path.Combine(backup, "backup-marker.txt"), "old-backup");
        File.WriteAllText(Path.Combine(staging, "staging-marker.txt"), "staged-candidate");
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            Version = "1.0.0",
            StagingDirectory = staging,
            WorkspaceDirectory = workspace,
            Destination = destination,
            PreviousRoot = destination,
            BackupDirectory = backup,
            HadExisting = true,
        });
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var originalJournal = File.ReadAllText(journalPath);

        for (var run = 0; run < 2; run++)
        {
            var report = store.Recover(root.Packages, root.Transactions);
            Assert.NotEmpty(report.Errors);
            Assert.Contains(report.Quarantined, item => item.Contains(Id, StringComparison.Ordinal) && item.Contains("原样隔离", StringComparison.Ordinal));
            Assert.Contains(Id, report.UnresolvedPackageIds);
            Assert.Contains(Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar), report.UnresolvedRoots);
            Assert.False(File.Exists(Path.Combine(workspace, "journal.json")));
            Assert.Equal("new-destination", File.ReadAllText(Path.Combine(destination, "destination-marker.txt")));
            Assert.Equal("old-backup", File.ReadAllText(Path.Combine(backup, "backup-marker.txt")));
            Assert.Equal("staged-candidate", File.ReadAllText(Path.Combine(staging, "staging-marker.txt")));
            Assert.Equal(originalJournal, File.ReadAllText(journalPath));
            Assert.True(File.Exists(Path.Combine(destination, "package.json")));
            Assert.True(File.Exists(Path.Combine(backup, "package.json")));
            Assert.True(File.Exists(Path.Combine(staging, "package.json")));
        }
    }

    [Fact]
    public void RecoveryRejectsInstallJournalWhoseCandidateVersionDoesNotMatchAndKeepsBackup()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var destination = root.Dir(Path.Combine("packages", Id));
        var backup = Path.Combine(root.Transactions, "backup-old");
        WriteZipToDirectory(destination);
        WriteZipToDirectory(backup);
        File.WriteAllText(Path.Combine(destination, "package.json"), Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"9.9.9\"", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(destination, "destination-marker.txt"), "invalid-candidate");
        File.WriteAllText(Path.Combine(backup, "backup-marker.txt"), "unique-old-backup");
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            Version = "1.0.0",
            StagingDirectory = Path.Combine(root.Transactions, "stage-gone", "candidate"),
            WorkspaceDirectory = Path.Combine(root.Transactions, "stage-gone"),
            Destination = destination,
            PreviousRoot = destination,
            BackupDirectory = backup,
            HadExisting = true,
        });

        var report = store.Recover(root.Packages, root.Transactions);
        Assert.Contains(report.Errors, item => item.Contains("安装版本", StringComparison.Ordinal));
        Assert.Contains(Id, report.UnresolvedPackageIds);
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.Equal("invalid-candidate", File.ReadAllText(Path.Combine(destination, "destination-marker.txt")));
        Assert.Equal("unique-old-backup", File.ReadAllText(Path.Combine(backup, "backup-marker.txt")));
    }

    [Fact]
    public void NewInstallWhoseWorkspaceCleanupFailsReportsPendingAndKeepsJournalForRecovery()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("plugin.zip");
        WriteZip(zip, ("demo/package.json", Manifest), ("demo/Demo.dll", "binary"), ("demo/data.txt", "v1"));
        var staged = store.Stage(zip, root.Packages, root.Transactions);
        var workspaceBlocker = Path.Combine(staged.WorkspaceDirectory, "workspace-extra.lock");
        using (var held = new FileStream(workspaceBlocker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
        {
            var receipt = store.CommitInstall(staged, root.Packages, root.Transactions);
            Assert.False(receipt.Replaced);
            Assert.True(receipt.CleanupPending);
            Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
            Assert.True(Directory.Exists(staged.WorkspaceDirectory));
            Assert.Equal("v1", File.ReadAllText(Path.Combine(root.Packages, Id, "data.txt")));
        }

        var recovered = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(recovered.Errors);
        Assert.NotEmpty(recovered.Recovered);
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(root.Packages, Id, "data.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_BeforeCutoverWithRealJournal_PreservesHealthyOldVersionAtSameOrDifferentPath(bool differentPath)
    {
        using var root = new TempRoot();
        var store = NewStore();
        var oldZip = root.File("v1.zip");
        WriteZip(oldZip, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(oldZip, root.Packages, root.Transactions);
        var oldRoot = differentPath ? root.Dir(Path.Combine("packages", "legacy-" + Id)) : Path.Combine(root.Packages, Id);
        if (differentPath)
        {
            Directory.CreateDirectory(root.Packages);
            store.CommitInstall(installed, root.Packages, root.Transactions, installed.StagingDirectory);
            // 将已安装的旧版本原样移到不同的既有路径，模拟更换安装位置前的合法事务。
            Directory.Move(Path.Combine(root.Packages, Id), oldRoot);
        }
        else
        {
            store.CommitInstall(installed, root.Packages, root.Transactions);
            oldRoot = Path.Combine(root.Packages, Id);
        }
        var newZip = root.File("v2.zip");
        var newManifest = Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal);
        WriteZip(newZip, ("package.json", newManifest), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(newZip, root.Packages, root.Transactions);
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new InvalidOperationException("模拟写日志后、切换前进程消失"),
        };
        var crashing = new PluginPackageStore(null, null, hooks);
        Assert.Throws<InvalidOperationException>(() => crashing.CommitInstall(staged, root.Packages, root.Transactions, oldRoot));
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var journal = File.ReadAllText(journalPath);
        Assert.Contains("CandidateDigest", journal, StringComparison.Ordinal);
        Assert.Contains("PreviousDigest", journal, StringComparison.Ordinal);

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Cleaned);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(oldRoot, "data.txt")));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(oldRoot, "Demo.dll")));
        Assert.False(Directory.Exists(Path.Combine(root.Packages, Id)) && differentPath);
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(oldRoot, "data.txt")));
    }

    [Fact]
    public void Recovery_AfterOldMovedBeforeNewMove_RollsBackVerifiedOldAndDropsUncommittedCandidate()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(v1, root.Packages, root.Transactions);
        store.CommitInstall(installed, root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var calls = 0;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                calls++;
                if (calls == 2) throw new InvalidOperationException("模拟旧包已备份、新包尚未就位时进程消失");
                Directory.Move(source, destination);
            },
        };
        var crashing = new PluginPackageStore(null, null, hooks);
        Assert.Throws<InvalidOperationException>(() => crashing.CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id)));
        Assert.False(Directory.Exists(Path.Combine(root.Packages, Id)));

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.RolledBack);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(Path.Combine(root.Packages, Id), "data.txt")));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
    }

    [Fact]
    public void Recovery_AfterNewMovedButBackupCleanupFails_KeepsNewAndRetriesToRecovered()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(v1, root.Packages, root.Transactions);
        store.CommitInstall(installed, root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        FileStream? backupLock = null;
        var hooks = new PluginPackageStoreHooks();
        hooks.MoveDirectory = (source, destination) =>
        {
            Directory.Move(source, destination);
            if (backupLock is null)
                backupLock = new FileStream(Path.Combine(destination, "package.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        };
        var committing = new PluginPackageStore(null, null, hooks);
        var receipt = committing.CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id));
        try
        {
            Assert.True(receipt.Replaced);
            Assert.True(receipt.CleanupPending);
            Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
            Assert.Equal("v2", File.ReadAllText(Path.Combine(Path.Combine(root.Packages, Id), "data.txt")));
        }
        finally
        {
            backupLock?.Dispose();
            backupLock = null;
        }

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Recovered);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(Path.Combine(root.Packages, Id), "data.txt")));
        Assert.False(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
    }

    [Fact]
    public void Recovery_AfterRollbackSucceededButJournalDeletionFailed_KeepsOldAndCleansOnlyCandidate()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(v1, root.Packages, root.Transactions);
        store.CommitInstall(installed, root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        FileStream? journalLock = null;
        var calls = 0;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                calls++;
                if (calls == 2) throw new IOException("模拟新包移入失败触发回滚");
                Directory.Move(source, destination);
                if (calls == 1) journalLock = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            },
        };
        var failing = new PluginPackageStore(null, null, hooks);
        try
        {
            Assert.Throws<PackageTransactionException>(() => failing.CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id)));
            Assert.Equal(3, calls);
            Assert.Equal("v1", File.ReadAllText(Path.Combine(Path.Combine(root.Packages, Id), "data.txt")));
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            journalLock?.Dispose();
            journalLock = null;
        }

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Cleaned);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(Path.Combine(root.Packages, Id), "data.txt")));
        Assert.False(File.Exists(journalPath));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
    }

    [Fact]
    public void Recovery_BeforeCutoverCleanupHitsRealJunction_RetriesToCleanStateWithoutBlockingVerifiedOldVersion()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(v1, root.Packages, root.Transactions);
        store.CommitInstall(installed, root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var outside = root.Dir("outside-cleanup-target");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "outside-marker.txt"), "must-survive");
        var link = Path.Combine(staged.WorkspaceDirectory, "cleanup-link");
        CreateJunction(link, outside);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var old = Path.Combine(root.Packages, Id);
        try
        {
            var crashing = new PluginPackageStore(null, null, new PluginPackageStoreHooks
            {
                MoveDirectory = (_, _) => throw new InvalidOperationException("模拟切换前进程消失，留下已校验候选与真实junction"),
            });
            Assert.Throws<InvalidOperationException>(() => crashing.CommitInstall(staged, root.Packages, root.Transactions, old));
            Assert.True(File.Exists(journalPath));

            var first = store.Recover(root.Packages, root.Transactions);

            Assert.Equal("v1", File.ReadAllText(Path.Combine(old, "data.txt")));
            Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(old, "Demo.dll")));
            Assert.Equal("must-survive", File.ReadAllText(Path.Combine(outside, "outside-marker.txt")));
            Assert.NotEmpty(first.Errors);
            Assert.True(File.Exists(journalPath));
            Assert.False(File.Exists(Path.Combine(staged.StagingDirectory, "package.json")), "真实junction清理应已删掉未提交候选内容，只留下无法删除的工作区目录壳。");

            var second = store.Recover(root.Packages, root.Transactions);

            Assert.Empty(second.Errors);
            Assert.NotEmpty(second.Cleaned);
            Assert.Equal("v1", File.ReadAllText(Path.Combine(old, "data.txt")));
            Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(old, "Demo.dll")));
            Assert.Equal("must-survive", File.ReadAllText(Path.Combine(outside, "outside-marker.txt")));
            Assert.False(Directory.Exists(staged.WorkspaceDirectory));
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link);
        }
    }

    [Fact]
    public void Recovery_BeforeCutoverCleanupLeavesOnlyWorkspaceShell_RetriesAfterVerifiedOldVersion()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(v1, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var outside = root.Dir("outside-cleanup-target");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "outside-marker.txt"), "must-survive");
        var link = Path.Combine(staged.WorkspaceDirectory, "cleanup-link");
        CreateJunction(link, outside);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var old = Path.Combine(root.Packages, Id);
        try
        {
            var crashing = new PluginPackageStore(null, null, new PluginPackageStoreHooks
            {
                MoveDirectory = (_, _) => throw new InvalidOperationException("模拟切换前进程消失，留下候选、真实junction与journal"),
            });
            Assert.Throws<InvalidOperationException>(() => crashing.CommitInstall(staged, root.Packages, root.Transactions, old));
            Assert.NotEmpty(store.Recover(root.Packages, root.Transactions).Errors);
            Assert.True(Directory.Exists(staged.StagingDirectory));

            // 第一次清理已移除junction及候选内容；再模拟目录空壳也被移除，只留下无法删除的workspace目录壳。
            Directory.Delete(staged.StagingDirectory, recursive: true);
            Assert.False(Directory.Exists(staged.StagingDirectory));

            var report = store.Recover(root.Packages, root.Transactions);

            Assert.Empty(report.Errors);
            Assert.NotEmpty(report.Cleaned);
            Assert.Equal("v1", File.ReadAllText(Path.Combine(old, "data.txt")));
            Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(old, "Demo.dll")));
            Assert.Equal("must-survive", File.ReadAllText(Path.Combine(outside, "outside-marker.txt")));
            Assert.False(Directory.Exists(staged.WorkspaceDirectory));
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link);
        }
    }

    [Fact]
    public void CommitInstall_WithRealJunctionInWorkspace_CleansFullyAndPreservesOutsideWhileKeepingVerifiedNewVersion()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(v1, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var outside = root.Dir("outside-cleanup-target");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "outside-marker.txt"), "must-survive");
        var link = Path.Combine(staged.WorkspaceDirectory, "cleanup-link");
        CreateJunction(link, outside);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var destination = Path.Combine(root.Packages, Id);
        try
        {
            var receipt = store.CommitInstall(staged, root.Packages, root.Transactions, destination);

            Assert.True(receipt.Replaced);
            // 实测：正常提交已将候选移出工作区；此处递归删除能完整移除junction与工作区并返回成功，与切换前残留子目录的半清理不同。
            Assert.False(receipt.CleanupPending);
            Assert.False(File.Exists(journalPath));
            Assert.False(Directory.Exists(staged.WorkspaceDirectory));
            Assert.False(Directory.Exists(link));
            Assert.Equal("v2", File.ReadAllText(Path.Combine(destination, "data.txt")));
            Assert.Equal("binary-v2", File.ReadAllText(Path.Combine(destination, "Demo.dll")));
            Assert.Equal("must-survive", File.ReadAllText(Path.Combine(outside, "outside-marker.txt")));

            var report = store.Recover(root.Packages, root.Transactions);

            Assert.Empty(report.Errors);
            Assert.Empty(report.Recovered);
            Assert.Empty(report.Cleaned);
            Assert.Empty(report.RolledBack);
            Assert.Empty(report.Quarantined);
            Assert.Empty(report.UnresolvedPackageIds);
            Assert.Empty(report.UnresolvedRoots);
            Assert.Equal("v2", File.ReadAllText(Path.Combine(destination, "data.txt")));
            Assert.Equal("binary-v2", File.ReadAllText(Path.Combine(destination, "Demo.dll")));
            Assert.Equal("must-survive", File.ReadAllText(Path.Combine(outside, "outside-marker.txt")));
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link);
        }
    }

    [Fact]
    public void UpgradeCommit_WorkspaceLockLeavesCleanupPending_AfterReleaseRecoveryCompletesWithoutOldProbeErrors()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(v1, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("demo/package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("demo/Demo.dll", "binary-v2"), ("demo/data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var destination = Path.Combine(root.Packages, Id);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        using (var held = new FileStream(Path.Combine(staged.WorkspaceDirectory, "workspace-extra.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
        {
            var receipt = store.CommitInstall(staged, root.Packages, root.Transactions, destination);

            Assert.True(receipt.Replaced);
            Assert.True(receipt.CleanupPending);
            Assert.True(File.Exists(journalPath));
            Assert.Equal("v2", File.ReadAllText(Path.Combine(destination, "data.txt")));
            Assert.Equal("binary-v2", File.ReadAllText(Path.Combine(destination, "Demo.dll")));
            Assert.False(Directory.Exists(staged.StagingDirectory));
            Assert.True(Directory.Exists(staged.WorkspaceDirectory));
        }

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Recovered);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(destination, "data.txt")));
        Assert.Equal("binary-v2", File.ReadAllText(Path.Combine(destination, "Demo.dll")));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void Recovery_LegacyV1Journal_AfterCommittedReplaceCleanupRetry_VerifiesBothDigestsAndFinishes()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(v1, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        FileStream? backupLock = null;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                Directory.Move(source, destination);
                if (backupLock is null)
                    backupLock = new FileStream(Path.Combine(destination, "package.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            },
        };
        var receipt = new PluginPackageStore(null, null, hooks).CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id));
        Assert.True(receipt.Replaced);
        Assert.True(receipt.CleanupPending);
        backupLock!.Dispose();
        backupLock = null;

        var destination = Path.Combine(root.Packages, Id);
        var backup = Assert.Single(Directory.GetDirectories(root.Transactions), item => Path.GetFileName(item).StartsWith("backup-", StringComparison.Ordinal));
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        // 锁阻断清理时递归删除可能已删掉未锁定文件；在自有TempRoot恢复旧版本完整原始字节，以重现旧运行时写日志时的备份状态。
        Directory.Delete(backup, recursive: true);
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(backup, "Demo.dll"), "binary-v1");
        File.WriteAllText(Path.Combine(backup, "data.txt"), "v1");
        var currentDestination = ComputeDirectoryDigestForTest(destination);
        var currentBackup = ComputeDirectoryDigestForTest(backup);
        var legacyDestination = ComputeDirectoryDigestV1ForTest(destination);
        var legacyBackup = ComputeDirectoryDigestV1ForTest(backup);
        Assert.NotEqual(currentDestination, legacyDestination);
        var journal = File.ReadAllText(journalPath);
        Assert.Contains(currentDestination, journal, StringComparison.Ordinal);
        Assert.Contains(currentBackup, journal, StringComparison.Ordinal);
        journal = journal.Replace(currentDestination, legacyDestination, StringComparison.Ordinal).Replace(currentBackup, legacyBackup, StringComparison.Ordinal);
        Assert.DoesNotContain(currentDestination, journal, StringComparison.Ordinal);
        Assert.DoesNotContain(currentBackup, journal, StringComparison.Ordinal);
        File.WriteAllText(journalPath, journal);

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Recovered);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(destination, "data.txt")));
        Assert.Equal("binary-v2", File.ReadAllText(Path.Combine(destination, "Demo.dll")));
        Assert.False(Directory.Exists(backup));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void Recovery_LegacyV1Journal_RollbackVerifiesOldBackupAndCandidateThenRestoresOld()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(v1, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"1.9.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var calls = 0;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                calls++;
                if (calls == 2) throw new InvalidOperationException("模拟旧包已改名备份、新包尚未移入时旧运行时中断");
                Directory.Move(source, destination);
            },
        };
        Assert.Throws<InvalidOperationException>(() => new PluginPackageStore(null, null, hooks).CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id)));
        var backup = Assert.Single(Directory.GetDirectories(root.Transactions), item => Path.GetFileName(item).StartsWith("backup-", StringComparison.Ordinal));
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var currentBackup = ComputeDirectoryDigestForTest(backup);
        var currentCandidate = ComputeDirectoryDigestForTest(staged.StagingDirectory);
        var legacyBackup = ComputeDirectoryDigestV1ForTest(backup);
        var legacyCandidate = ComputeDirectoryDigestV1ForTest(staged.StagingDirectory);
        var journal = File.ReadAllText(journalPath);
        Assert.Contains(currentBackup, journal, StringComparison.Ordinal);
        Assert.Contains(currentCandidate, journal, StringComparison.Ordinal);
        journal = journal.Replace(currentBackup, legacyBackup, StringComparison.Ordinal).Replace(currentCandidate, legacyCandidate, StringComparison.Ordinal);
        File.WriteAllText(journalPath, journal);

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.RolledBack);
        Assert.NotEmpty(report.Cleaned);
        Assert.Empty(report.UnresolvedPackageIds);
        var restored = Path.Combine(root.Packages, Id);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(restored, "data.txt")));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(restored, "Demo.dll")));
        Assert.Contains("\"version\": \"1.0.0\"", File.ReadAllText(Path.Combine(restored, "package.json")), StringComparison.Ordinal);
        Assert.False(Directory.Exists(backup));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void Recovery_LegacyV1Journal_TamperedDestinationDoesNotMatchOldDigestAndPreservesBackup()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var destination = root.Dir(Path.Combine("packages", Id));
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "package.json"), Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(destination, "Demo.dll"), "binary-v2");
        File.WriteAllText(Path.Combine(destination, "data.txt"), "v2-original");
        var legacyCandidate = ComputeDirectoryDigestV1ForTest(destination);
        File.WriteAllText(Path.Combine(destination, "data.txt"), "v2-tampered");
        var backup = root.Dir(Path.Combine("plugin-txn", "backup-old"));
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(backup, "Demo.dll"), "binary-v1");
        File.WriteAllText(Path.Combine(backup, "data.txt"), "v1");
        var workspace = root.Dir(Path.Combine("plugin-txn", "workspace-gone"));
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            Version = "2.0.0",
            StagingDirectory = Path.Combine(workspace, "candidate"),
            WorkspaceDirectory = workspace,
            Destination = destination,
            PreviousRoot = destination,
            BackupDirectory = backup,
            HadExisting = true,
            PreviousVersion = "1.0.0",
            PreviousId = Id,
            PreviousDigest = ComputeDirectoryDigestV1ForTest(backup),
            CandidateDigest = legacyCandidate,
        });

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Contains(report.Errors, item => item.Contains("摘要", StringComparison.Ordinal));
        Assert.Contains(Id, report.UnresolvedPackageIds);
        Assert.Contains(Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar), report.UnresolvedRoots);
        Assert.Equal("v2-tampered", File.ReadAllText(Path.Combine(destination, "data.txt")));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(backup, "data.txt")));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(backup, "Demo.dll")));
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.DoesNotContain(report.Cleaned, item => item.Contains("已清理旧版本备份", StringComparison.Ordinal));
    }

    [Fact]
    public void Recovery_LegacyV1Journal_ReparseTreeIsNotAcceptedByLegacyFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TempRoot();
        var store = NewStore();
        var destination = root.Dir(Path.Combine("packages", Id));
        Directory.CreateDirectory(destination);
        WriteZipToDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "package.json"), Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(destination, "Demo.dll"), "binary-v2");
        File.WriteAllText(Path.Combine(destination, "data.txt"), "v2");
        var legacyWithoutLink = ComputeDirectoryDigestV1ForTest(destination);
        var outside = root.Dir("outside-empty-target");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(destination, "linked-empty");
        CreateJunction(link, outside);
        var backup = root.Dir(Path.Combine("plugin-txn", "backup-old"));
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(backup, "Demo.dll"), "binary-v1");
        File.WriteAllText(Path.Combine(backup, "data.txt"), "v1");
        var workspace = root.Dir(Path.Combine("plugin-txn", "workspace-gone"));
        try
        {
            WriteJournal(root.Transactions, new
            {
                Operation = "install",
                PackageId = Id,
                Version = "2.0.0",
                StagingDirectory = Path.Combine(workspace, "candidate"),
                WorkspaceDirectory = workspace,
                Destination = destination,
                PreviousRoot = destination,
                BackupDirectory = backup,
                HadExisting = true,
                PreviousVersion = "1.0.0",
                PreviousId = Id,
                PreviousDigest = ComputeDirectoryDigestV1ForTest(backup),
                CandidateDigest = legacyWithoutLink,
            });

            var report = store.Recover(root.Packages, root.Transactions);

            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            Assert.Contains(report.Errors, item => item.Contains("摘要", StringComparison.Ordinal));
            Assert.Contains(Id, report.UnresolvedPackageIds);
            Assert.True(File.Exists(Path.Combine(backup, "data.txt")), "含重解析点的树不得降级到旧v1核验并删除旧备份。");
            Assert.Equal("v1", File.ReadAllText(Path.Combine(backup, "data.txt")));
            Assert.Equal("v2", File.ReadAllText(Path.Combine(destination, "data.txt")));
            Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
            Assert.DoesNotContain(report.Cleaned, item => item.Contains("已清理旧版本备份", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link);
        }
    }

    [Fact]
    public void Recovery_BeforeCutoverAtDifferentPath_DamagedUncommittedCandidateDoesNotBlockVerifiedOldVersion()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var oldZip = root.File("v1.zip");
        WriteZip(oldZip, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(oldZip, root.Packages, root.Transactions);
        var oldRoot = root.Dir(Path.Combine("packages", "legacy-" + Id));
        Directory.CreateDirectory(root.Packages);
        store.CommitInstall(installed, root.Packages, root.Transactions, installed.StagingDirectory);
        Directory.Move(Path.Combine(root.Packages, Id), oldRoot);
        var oldDigestBefore = ComputeDirectoryDigestForTest(oldRoot);
        var newZip = root.File("v2.zip");
        WriteZip(newZip, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(newZip, root.Packages, root.Transactions);
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new InvalidOperationException("模拟异路径升级已写真实journal、切换前进程消失"),
        };
        Assert.Throws<InvalidOperationException>(() => new PluginPackageStore(null, null, hooks).CommitInstall(staged, root.Packages, root.Transactions, oldRoot));
        var destination = Path.Combine(root.Packages, Id);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        Assert.Contains("CandidateDigest", File.ReadAllText(journalPath), StringComparison.Ordinal);
        Assert.True(Directory.Exists(staged.StagingDirectory));
        Assert.True(Directory.Exists(oldRoot));
        Assert.False(Directory.Exists(destination));
        // 旧版本仍在原路径且严格匹配journal旧摘要；仅破坏从未提交的新候选，模拟写入/清理中途损坏或空壳。
        File.Delete(Path.Combine(staged.StagingDirectory, "package.json"));
        File.Delete(Path.Combine(staged.StagingDirectory, "Demo.dll"));
        File.WriteAllText(Path.Combine(staged.StagingDirectory, "data.txt"), "partial-different-path-candidate");

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Cleaned);
        Assert.Empty(report.RolledBack);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Equal(oldDigestBefore, ComputeDirectoryDigestForTest(oldRoot));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(oldRoot, "data.txt")));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(oldRoot, "Demo.dll")));
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void Uninstall_JournalDeletionLocked_AfterTrashAlreadyRemoved_ReleaseLockRecoveryClearsPendingJournal()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("uninstall.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(zip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var packageDir = Path.Combine(root.Packages, Id);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        FileStream? journalLock = null;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                Directory.Move(source, destination);
                // journal已落盘、目录已移入事务回收站后真实持有读共享锁，使随后File.Delete journal得到共享冲突。
                journalLock = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            },
        };
        PluginPackageStore? failing = new PluginPackageStore(null, null, hooks);
        PackageUninstallReceipt receipt;
        try
        {
            receipt = failing.Uninstall(Id, packageDir, root.Packages, root.Transactions);
            Assert.True(receipt.CleanupPending);
            Assert.False(Directory.Exists(packageDir));
            Assert.True(File.Exists(journalPath));
            Assert.Empty(Directory.GetDirectories(root.Transactions));
            Assert.False(Directory.Exists(receipt.TrashPath));
        }
        finally
        {
            journalLock?.Dispose();
            journalLock = null;
        }

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Cleaned);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.False(Directory.Exists(packageDir));
        Assert.False(File.Exists(journalPath));
        var another = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(another.Errors);
        Assert.Empty(another.Cleaned);
    }

    [Fact]
    public void Uninstall_TrashDeletionPending_AfterReleasingInnerFileLock_RecoveryRemovesTrashAndJournal()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("uninstall-trash-lock.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(zip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var packageDir = Path.Combine(root.Packages, Id);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        FileStream? innerLock = null;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                Directory.Move(source, destination);
                // 真实Uninstall已把整个包移入回收站；此时锁住回收站内数据文件，令递归删除无法完成。
                innerLock = new FileStream(Path.Combine(destination, "data.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
            },
        };
        var failing = new PluginPackageStore(null, null, hooks);
        PackageUninstallReceipt receipt;
        try
        {
            receipt = failing.Uninstall(Id, packageDir, root.Packages, root.Transactions);
            Assert.True(receipt.CleanupPending);
            Assert.False(Directory.Exists(packageDir));
            Assert.True(Directory.Exists(receipt.TrashPath));
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            innerLock?.Dispose();
            innerLock = null;
        }

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Recovered);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.False(Directory.Exists(packageDir));
        Assert.False(Directory.Exists(receipt.TrashPath));
        Assert.False(File.Exists(journalPath));
        Assert.Empty(Directory.GetFileSystemEntries(root.Packages));
        Assert.Empty(Directory.GetFileSystemEntries(root.Transactions));
    }

    [Fact]
    public void Recovery_LegacyVersionlessDifferentPathJournalBeforeCutover_PreservesHealthyOldAtPrevious()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var oldZip = root.File("legacy-v1.zip");
        WriteZip(oldZip, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(oldZip, root.Packages, root.Transactions);
        var oldRoot = root.Dir(Path.Combine("packages", "legacy-" + Id));
        Directory.CreateDirectory(root.Packages);
        store.CommitInstall(installed, root.Packages, root.Transactions, installed.StagingDirectory);
        Directory.Move(Path.Combine(root.Packages, Id), oldRoot);
        var oldDigestBefore = ComputeDirectoryDigestForTest(oldRoot);
        var newZip = root.File("v2.zip");
        WriteZip(newZip, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(newZip, root.Packages, root.Transactions);
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new InvalidOperationException("模拟异路径升级写日志后、切换前进程消失"),
        };
        Assert.Throws<InvalidOperationException>(() => new PluginPackageStore(null, null, hooks).CommitInstall(staged, root.Packages, root.Transactions, oldRoot));
        var destination = Path.Combine(root.Packages, Id);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        // 真实当前事务日志去掉v2摘要/版本字段，只保留更早运行时实际写过的版本无关字段形状。
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(journalPath))!.AsObject();
        foreach (var field in new[] { "Version", "PreviousId", "PreviousVersion", "PreviousDigest", "CandidateDigest" })
            Assert.True(legacy.Remove(field), "当前真实journal应包含后续新增字段 " + field);
        File.WriteAllText(journalPath, legacy.ToJsonString());
        Assert.True(Directory.Exists(oldRoot));
        Assert.True(Directory.Exists(staged.StagingDirectory));
        Assert.False(Directory.Exists(destination));

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Cleaned);
        Assert.Empty(report.RolledBack);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Equal(oldDigestBefore, ComputeDirectoryDigestForTest(oldRoot));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(oldRoot, "data.txt")));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(oldRoot, "Demo.dll")));
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void Recovery_LegacyVersionlessDifferentPathPreviousWithWrongId_PreservesOldCandidateAndJournal()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var oldRoot = root.Dir(Path.Combine("packages", "legacy-" + Id));
        WriteZipToDirectory(oldRoot);
        File.WriteAllText(Path.Combine(oldRoot, "package.json"), Manifest.Replace("\"id\": \"example.demo\"", "\"id\": \"other.demo\"", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(oldRoot, "old-unique.txt"), "not-the-transaction-old-package");
        var destination = Path.Combine(root.Packages, Id);
        var backup = Path.Combine(root.Transactions, "backup-old");
        var workspace = root.Dir(Path.Combine("plugin-txn", "stage-old"));
        var staging = Path.Combine(workspace, "candidate");
        WriteZipToDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "package.json"), Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(staging, "candidate-unique.txt"), "uncommitted-new");
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            StagingDirectory = staging,
            WorkspaceDirectory = workspace,
            Destination = destination,
            PreviousRoot = oldRoot,
            BackupDirectory = backup,
            HadExisting = true,
        });

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Contains(report.Errors, item => item.Contains("旧版本原路径", StringComparison.Ordinal) && item.Contains("包 ID", StringComparison.Ordinal));
        Assert.Contains(Id, report.UnresolvedPackageIds);
        Assert.Empty(report.Cleaned);
        Assert.Empty(report.RolledBack);
        Assert.Equal("not-the-transaction-old-package", File.ReadAllText(Path.Combine(oldRoot, "old-unique.txt")));
        Assert.Equal("uncommitted-new", File.ReadAllText(Path.Combine(staging, "candidate-unique.txt")));
        Assert.True(File.Exists(Path.Combine(staging, "package.json")));
        Assert.False(Directory.Exists(destination));
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
    }

    [Fact]
    public void Recovery_AfterFreshInstallJournalBeforeFirstMove_CleansUncommittedCandidateAndJournal()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var zip = root.File("fresh-v1.zip");
        WriteZip(zip, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var staged = store.Stage(zip, root.Packages, root.Transactions);
        var destination = Path.Combine(root.Packages, Id);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new InvalidOperationException("模拟全新安装已写journal、首次移动前进程消失"),
        };
        Assert.Throws<InvalidOperationException>(() => new PluginPackageStore(null, null, hooks).CommitInstall(staged, root.Packages, root.Transactions));
        var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(journalPath))!.AsObject();
        Assert.False(journal["HadExisting"]!.GetValue<bool>());
        Assert.False(Directory.Exists(destination));
        Assert.True(Directory.Exists(staged.StagingDirectory));
        Assert.NotNull(journal["CandidateDigest"]!.GetValue<string>());

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Cleaned);
        Assert.Empty(report.Recovered);
        Assert.Empty(report.RolledBack);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
        var another = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(another.Errors);
        Assert.Empty(another.Cleaned);
    }

    [Fact]
    public void Recovery_LegacyStagingDifferentSameLengthContent_PreservesCompleteTargetAndQuarantinesCandidate()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var target = root.Dir(Path.Combine("packages", Id));
        var leftover = root.Dir(Path.Combine("packages", Id + ".staging-def456"));
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(leftover);
        var v2Manifest = Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"1.0.1\"", StringComparison.Ordinal);
        Assert.NotEqual(Manifest, v2Manifest);
        File.WriteAllText(Path.Combine(target, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(target, "Demo.dll"), "binary");
        File.WriteAllText(Path.Combine(target, "data.txt"), "old1");
        File.WriteAllText(Path.Combine(leftover, "package.json"), v2Manifest);
        File.WriteAllText(Path.Combine(leftover, "Demo.dll"), "BINARY");
        File.WriteAllText(Path.Combine(leftover, "data.txt"), "new2");
        var sameLengthDifferentBytes = Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .Select(file => (Relative: Path.GetRelativePath(target, file), OldBytes: File.ReadAllBytes(file), NewBytes: File.ReadAllBytes(Path.Combine(leftover, Path.GetRelativePath(target, file)))))
            .ToArray();
        Assert.Equal(3, sameLengthDifferentBytes.Length);
        Assert.All(sameLengthDifferentBytes, pair => Assert.False(pair.OldBytes.SequenceEqual(pair.NewBytes)));
        Assert.All(sameLengthDifferentBytes, pair => Assert.Equal(pair.OldBytes.Length, pair.NewBytes.Length));

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.Empty(report.Recovered);
        Assert.NotEmpty(report.Quarantined);
        Assert.Contains(report.Quarantined, item => item.Contains("目标版本完整，未覆盖", StringComparison.Ordinal));
        using var preserved = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, "package.json")));
        Assert.Equal("1.0.0", preserved.RootElement.GetProperty("version").GetString());
        Assert.Equal("binary", File.ReadAllText(Path.Combine(target, "Demo.dll")));
        Assert.Equal("old1", File.ReadAllText(Path.Combine(target, "data.txt")));
        Assert.False(Directory.Exists(leftover));
        var quarantined = Assert.Single(Directory.GetDirectories(root.Transactions), directory => Path.GetFileName(directory).StartsWith("quarantine-legacy-", StringComparison.Ordinal));
        Assert.Equal("new2", File.ReadAllText(Path.Combine(quarantined, "data.txt")));
        Assert.Empty(Directory.GetDirectories(root.Transactions, "quarantine-old-*"));
    }

    [Fact]
    public void Recovery_LegacyStagingIdenticalSubset_StillPromotesCompleteCandidate()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var target = root.Dir(Path.Combine("packages", Id));
        var leftover = root.Dir(Path.Combine("packages", Id + ".staging-abc123"));
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(target, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(target, "Demo.dll"), "binary");
        File.WriteAllText(Path.Combine(leftover, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(leftover, "Demo.dll"), "binary");
        File.WriteAllText(Path.Combine(leftover, "data.txt"), "only-in-complete-candidate");

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Recovered);
        Assert.False(Directory.Exists(leftover));
        Assert.Equal("only-in-complete-candidate", File.ReadAllText(Path.Combine(target, "data.txt")));
        Assert.Contains(report.Quarantined, item => item.StartsWith("旧目标可能不完整", StringComparison.Ordinal));
    }

    [Fact]
    public void Recovery_LegacyVersionlessDamagedUncommittedStaging_DoesNotBlockHealthyOldAtDestination()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var oldZip = root.File("old-v1.zip");
        WriteZip(oldZip, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "old-healthy"));
        store.CommitInstall(store.Stage(oldZip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var destination = Path.Combine(root.Packages, Id);
        var oldBytes = Directory.GetFiles(destination, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).Select(File.ReadAllBytes).ToArray();
        var newZip = root.File("new-v2.zip");
        WriteZip(newZip, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"1.0.1\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "candidate-unpublished"));
        var staged = store.Stage(newZip, root.Packages, root.Transactions);
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        var interrupted = new PluginPackageStore(null, null, new PluginPackageStoreHooks
        {
            MoveDirectory = (_, _) => throw new InvalidOperationException("模拟写journal后首次Move前中断"),
        });
        Assert.Throws<InvalidOperationException>(() => interrupted.CommitInstall(staged, root.Packages, root.Transactions, destination));
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(journalPath))!.AsObject();
        Assert.True(legacy["HadExisting"]!.GetValue<bool>());
        Assert.True(legacy["CandidateDigest"]!.GetValue<string>().Length > 0);
        foreach (var laterField in new[] { "Version", "CandidateDigest", "PreviousId", "PreviousVersion", "PreviousDigest" }) legacy.Remove(laterField);
        File.WriteAllText(journalPath, legacy.ToJsonString());
        // 只损坏从未提交的真实暂存候选；正式旧目录、其摘要和所有journal路径均保持原样。
        File.WriteAllText(Path.Combine(staged.StagingDirectory, "package.json"), "{ truncated-uncommitted-candidate");
        Assert.True(Directory.Exists(destination));
        Assert.True(Directory.Exists(staged.StagingDirectory));

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.Empty(report.RolledBack);
        Assert.NotEmpty(report.Cleaned);
        Assert.True(Directory.Exists(destination));
        Assert.Equal(oldBytes, Directory.GetFiles(destination, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).Select(File.ReadAllBytes).ToArray());
        Assert.Equal("old-healthy", File.ReadAllText(Path.Combine(destination, "data.txt")));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
        var again = store.Recover(root.Packages, root.Transactions);
        Assert.Empty(again.Errors);
        Assert.Empty(again.Cleaned);
    }

    [Fact]
    public void Recovery_LegitimateInstalledIdEndingWithStagingSuffix_IsNotQuarantinedAsLeftover()
    {
        using var root = new TempRoot();
        var store = NewStore();
        const string legitimateId = "example.demo.staging-abc123";
        var legitimateManifest = Manifest.Replace("\"id\": \"example.demo\"", "\"id\": \"" + legitimateId + "\"", StringComparison.Ordinal);
        Assert.NotEqual(Manifest, legitimateManifest);
        Assert.True(ManifestValidator.IsValidPackageId(legitimateId));
        var zip = root.File("legit-staging-looking-id.zip");
        WriteZip(zip, ("package.json", legitimateManifest), ("Demo.dll", "real-installed-binary"), ("data.txt", "real-installed-data"));
        var staged = store.Stage(zip, root.Packages, root.Transactions);
        var receipt = store.CommitInstall(staged, root.Packages, root.Transactions);
        var installed = receipt.InstallPath;
        Assert.Equal(Path.Combine(root.Packages, legitimateId), installed);
        Assert.False(receipt.CleanupPending);
        Assert.True(File.Exists(Path.Combine(installed, "package.json")));
        Assert.True(Directory.Exists(installed));

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.Empty(report.Quarantined);
        Assert.Empty(report.UnresolvedRoots);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.False(report.Recovered.Any());
        Assert.True(Directory.Exists(installed), "合法已发布ID目录被当作遗留暂存移走。");
        Assert.Equal("real-installed-binary", File.ReadAllText(Path.Combine(installed, "Demo.dll")));
        Assert.Equal("real-installed-data", File.ReadAllText(Path.Combine(installed, "data.txt")));
        using var actual = JsonDocument.Parse(File.ReadAllText(Path.Combine(installed, "package.json")));
        Assert.Equal(legitimateId, actual.RootElement.GetProperty("id").GetString());
        Assert.Equal(installed, Assert.Single(Directory.GetDirectories(root.Packages)));
        Assert.False(Directory.Exists(Path.Combine(root.Packages, "example.demo")));
    }

    [Fact]
    public void Recovery_LegitimateStagingLikeIdInstalledForNewerHost_IsNotQuarantinedAsLeftover()
    {
        using var root = new TempRoot();
        var store = NewStore();
        const string legitimateId = "example.demo.staging-abc123";
        var legitimateManifest = Manifest.Replace("\"id\": \"example.demo\"", "\"id\": \"" + legitimateId + "\"", StringComparison.Ordinal);
        var zip = root.File("newer-host-plugin.zip");
        WriteZip(zip, ("package.json", legitimateManifest), ("Demo.dll", "newer-host-binary"), ("data.txt", "newer-host-data"));
        var staged = store.Stage(zip, root.Packages, root.Transactions);
        var receipt = store.CommitInstall(staged, root.Packages, root.Transactions);
        var installed = receipt.InstallPath;
        Assert.False(receipt.CleanupPending);
        Assert.True(Directory.Exists(installed));
        // 模型：插件由更新的宿主安装并留在同一数据根；当前旧宿主只能看到“不兼容”，不能因此把它当损坏暂存移走。
        var manifestPath = Path.Combine(installed, "package.json");
        var futureRequirement = legitimateManifest.Replace("\"minimumHostVersion\": \"0.2.0-preview.4\"", "\"minimumHostVersion\": \"99.0.0\"", StringComparison.Ordinal);
        Assert.NotEqual(legitimateManifest, futureRequirement);
        File.WriteAllText(manifestPath, futureRequirement);
        var parsed = new ManifestParser().Parse(manifestPath);
        Assert.Equal(legitimateId, parsed.Id);
        Assert.Equal("99.0.0", parsed.MinimumHostVersion);
        var validation = new ManifestValidator().Validate(parsed, installed);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, error => error.Code == "host-incompatible");

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.Empty(report.Quarantined);
        Assert.Empty(report.UnresolvedRoots);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.True(Directory.Exists(installed), "暂不兼容的合法已安装插件被当作遗留暂存移出发现根。");
        Assert.Equal(futureRequirement, File.ReadAllText(manifestPath));
        Assert.Equal("newer-host-binary", File.ReadAllText(Path.Combine(installed, "Demo.dll")));
        Assert.Equal("newer-host-data", File.ReadAllText(Path.Combine(installed, "data.txt")));
        Assert.Equal(installed, Assert.Single(Directory.GetDirectories(root.Packages)));
    }

    [Fact]
    public async Task Recovery_CompleteLegacyStagingForNewerHost_IsDeferredInPlaceAndNotQuarantined()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var oldZip = root.File("old-host-installed.zip");
        WriteZip(oldZip, ("package.json", Manifest), ("Demo.dll", "old-healthy-binary"), ("data.txt", "old-healthy-data"));
        var oldStaged = store.Stage(oldZip, root.Packages, root.Transactions);
        var oldReceipt = store.CommitInstall(oldStaged, root.Packages, root.Transactions);
        var target = Path.Combine(root.Packages, Id);
        Assert.Equal(target, oldReceipt.InstallPath);
        Assert.False(oldReceipt.CleanupPending);
        Assert.True(Directory.Exists(target));

        // 从真实Stage的工作区取完整候选，再以旧版命名规则遗留到packages根，模拟新宿主解包/写入候选后中断、随后旧宿主启动。
        var v2Manifest = Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal);
        Assert.NotEqual(Manifest, v2Manifest);
        var futureZip = root.File("newer-host-candidate.zip");
        WriteZip(futureZip, ("package.json", v2Manifest), ("Demo.dll", "future-complete-binary"), ("data.txt", "future-complete-data"));
        var staged = store.Stage(futureZip, root.Packages, root.Transactions);
        var orphan = root.Dir(Path.Combine("packages", Id + ".staging-abc123"));
        Directory.CreateDirectory(orphan);
        foreach (var file in Directory.EnumerateFiles(staged.StagingDirectory, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(orphan, Path.GetRelativePath(staged.StagingDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        store.Discard(staged);
        var orphanManifest = Path.Combine(orphan, "package.json");
        var futureRequirement = v2Manifest.Replace("\"minimumHostVersion\": \"0.2.0-preview.4\"", "\"minimumHostVersion\": \"99.0.0\"", StringComparison.Ordinal);
        Assert.NotEqual(v2Manifest, futureRequirement);
        File.WriteAllText(orphanManifest, futureRequirement);
        var parsed = new ManifestParser().Parse(orphanManifest);
        Assert.Equal(Id, parsed.Id);
        Assert.Equal("2.0.0", parsed.Version);
        Assert.Equal("99.0.0", parsed.MinimumHostVersion);
        var validation = new ManifestValidator().Validate(parsed, orphan);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, error => error.Code == "host-incompatible");

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.Empty(report.Quarantined);
        Assert.Empty(report.Recovered);
        Assert.Empty(report.RolledBack);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Empty(report.UnresolvedRoots);
        Assert.True(Directory.Exists(orphan), "结构完整但当前宿主暂不兼容的遗留暂存被误当损坏移走。");
        Assert.Equal(futureRequirement, File.ReadAllText(orphanManifest));
        Assert.Equal("future-complete-binary", File.ReadAllText(Path.Combine(orphan, "Demo.dll")));
        Assert.Equal("future-complete-data", File.ReadAllText(Path.Combine(orphan, "data.txt")));
        Assert.Equal("old-healthy-binary", File.ReadAllText(Path.Combine(target, "Demo.dll")));
        Assert.Equal("old-healthy-data", File.ReadAllText(Path.Combine(target, "data.txt")));
        Assert.Equal(2, Directory.GetDirectories(root.Packages).Length);
        Assert.Equal(target, Assert.Single(Directory.GetDirectories(root.Packages), directory => !Path.GetFileName(directory).Contains(".staging-", StringComparison.Ordinal)));

        var discovery = await new PackageDiscoveryService(new ManifestParser(), new ManifestValidator(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PackageDiscoveryService>.Instance)
            .DiscoverAsync(root.Packages);
        var discovered = Assert.Single(discovery.Packages);
        Assert.Equal(target, discovered.RootPath);
        Assert.Equal("1.0.0", discovered.Manifest.Version);
        var failure = Assert.Single(discovery.Failures);
        Assert.Equal(orphan, failure.Path);
        Assert.Equal("invalid-manifest", failure.Code);
        Assert.Contains("host-incompatible", failure.Message);
        var deferred = Assert.Single(report.DeferredForOtherHost);
        Assert.Contains(Id + ".staging-abc123", deferred);

        // 不能仅凭host-incompatible就保留：同样结构声明未来宿主、但入口程序集确实缺失的暂存仍是损坏候选。
        var broken = root.Dir(Path.Combine("packages", "broken.demo.staging-0a1b2c"));
        Directory.CreateDirectory(broken);
        var brokenManifest = futureRequirement.Replace("\"id\": \"example.demo\"", "\"id\": \"broken.demo\"").Replace("\"version\": \"2.0.0\"", "\"version\": \"1.0.0\"");
        Assert.NotEqual(futureRequirement, brokenManifest);
        File.WriteAllText(Path.Combine(broken, "package.json"), brokenManifest);
        var brokenParsed = new ManifestParser().Parse(Path.Combine(broken, "package.json"));
        Assert.Equal("broken.demo", brokenParsed.Id);
        var brokenValidation = new ManifestValidator().Validate(brokenParsed, broken);
        Assert.False(brokenValidation.IsValid);
        Assert.Contains(brokenValidation.Errors, error => error.Code == "host-incompatible");

        var second = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(second.Errors);
        Assert.Empty(second.Recovered);
        Assert.Empty(second.RolledBack);
        Assert.Empty(second.UnresolvedPackageIds);
        Assert.Empty(second.UnresolvedRoots);
        var quarantined = Assert.Single(second.Quarantined);
        Assert.Contains("broken.demo.staging-0a1b2c", quarantined);
        Assert.Contains(Id + ".staging-abc123", Assert.Single(second.DeferredForOtherHost));
        Assert.False(Directory.Exists(broken));
        Assert.True(Directory.Exists(orphan));
        Assert.Equal(futureRequirement, File.ReadAllText(orphanManifest));
        Assert.Equal("old-healthy-binary", File.ReadAllText(Path.Combine(target, "Demo.dll")));
    }

    private static PluginPackageStore NewStore() => new();

    [Fact]
    public void Recovery_LegacyStagingBesideInstalledFutureHostTarget_PreservesTargetAndQuarantinesCandidate()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var installedZip = root.File("installed-by-newer-host.zip");
        WriteZip(installedZip, ("package.json", Manifest), ("Demo.dll", "installed-future-binary"), ("data.txt", "installed-future-data"));
        var installedReceipt = store.CommitInstall(store.Stage(installedZip, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var target = Path.Combine(root.Packages, Id);
        Assert.Equal(target, installedReceipt.InstallPath);
        Assert.False(installedReceipt.CleanupPending);

        // 正式目标由兼容更新版本的宿主安装，文件结构完整，只是当前旧宿主不能加载它。
        // 恢复未提交遗留暂存时，“当前宿主不兼容”不能成为撤下正式目标的理由。
        var manifestPath = Path.Combine(target, "package.json");
        var futureRequirement = Manifest.Replace("\"minimumHostVersion\": \"0.2.0-preview.4\"", "\"minimumHostVersion\": \"99.0.0\"", StringComparison.Ordinal);
        Assert.NotEqual(Manifest, futureRequirement);
        File.WriteAllText(manifestPath, futureRequirement);
        var installedValidation = new ManifestValidator().Validate(new ManifestParser().Parse(manifestPath), target);
        Assert.False(installedValidation.IsValid);
        Assert.Contains(installedValidation.Errors, error => error.Code == "host-incompatible");

        // 从真实Stage工作区取一个当前宿主可加载的未提交候选，以旧命名规则遗留到packages根。
        var candidateManifest = Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"1.0.1\"", StringComparison.Ordinal);
        Assert.NotEqual(Manifest, candidateManifest);
        var candidateZip = root.File("uncommitted-current-host-candidate.zip");
        WriteZip(candidateZip, ("package.json", candidateManifest), ("Demo.dll", "uncommitted-candidate-binary"), ("data.txt", "uncommitted-candidate-data"));
        var staged = store.Stage(candidateZip, root.Packages, root.Transactions);
        var orphan = root.Dir(Path.Combine("packages", Id + ".staging-abc123"));
        Directory.CreateDirectory(orphan);
        foreach (var file in Directory.EnumerateFiles(staged.StagingDirectory, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(orphan, Path.GetRelativePath(staged.StagingDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        store.Discard(staged);

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.Empty(report.Recovered);
        Assert.DoesNotContain(report.UnresolvedPackageIds, id => id == Id);
        Assert.DoesNotContain(report.UnresolvedRoots, path => string.Equals(path.TrimEnd(Path.DirectorySeparatorChar), target.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Quarantined, item => item.Contains("目标版本完整，未覆盖", StringComparison.Ordinal));
        Assert.True(Directory.Exists(target), "当前宿主暂不兼容的完整正式目标被未提交遗留暂存替换了。");
        Assert.Equal(futureRequirement, File.ReadAllText(manifestPath));
        Assert.Equal("installed-future-binary", File.ReadAllText(Path.Combine(target, "Demo.dll")));
        Assert.Equal("installed-future-data", File.ReadAllText(Path.Combine(target, "data.txt")));
        Assert.False(Directory.Exists(orphan));
        var quarantined = Assert.Single(Directory.GetDirectories(root.Transactions), directory => Path.GetFileName(directory).StartsWith("quarantine-legacy-", StringComparison.Ordinal));
        Assert.Equal(candidateManifest, File.ReadAllText(Path.Combine(quarantined, "package.json")));
        Assert.Equal("uncommitted-candidate-binary", File.ReadAllText(Path.Combine(quarantined, "Demo.dll")));
        Assert.Equal("uncommitted-candidate-data", File.ReadAllText(Path.Combine(quarantined, "data.txt")));
        Assert.Empty(Directory.GetDirectories(root.Transactions, "quarantine-old-*"));
        Assert.Equal(target, Assert.Single(Directory.GetDirectories(root.Packages)));
    }

    [Fact]
    public void Recovery_FutureHostInstalledTargetMissingEntry_StillAllowsCompleteLegacyStagingPromotion()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var target = root.Dir(Path.Combine("packages", Id));
        Directory.CreateDirectory(target);
        // 同样声明未来宿主，但正式目录缺少入口程序集：不是“结构完整的已安装版本”，不能借放宽兼容性保护损坏目标。
        var futureIncomplete = Manifest.Replace("\"minimumHostVersion\": \"0.2.0-preview.4\"", "\"minimumHostVersion\": \"99.0.0\"", StringComparison.Ordinal);
        Assert.NotEqual(Manifest, futureIncomplete);
        File.WriteAllText(Path.Combine(target, "package.json"), futureIncomplete);
        var leftover = root.Dir(Path.Combine("packages", Id + ".staging-abc123"));
        WriteZipToDirectory(leftover);

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.Recovered);
        Assert.Contains(report.Quarantined, item => item.StartsWith("旧目标可能不完整", StringComparison.Ordinal));
        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(target));
        Assert.Equal(Manifest, File.ReadAllText(Path.Combine(target, "package.json")));
        Assert.Equal("binary", File.ReadAllText(Path.Combine(target, "Demo.dll")));
        var old = Assert.Single(Directory.GetDirectories(root.Transactions, "quarantine-old-*"));
        Assert.Equal(futureIncomplete, File.ReadAllText(Path.Combine(old, "package.json")));
        Assert.False(File.Exists(Path.Combine(old, "Demo.dll")));
        Assert.Empty(Directory.GetDirectories(root.Transactions, "quarantine-legacy-*"));
    }

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
    }

    private static void WriteZipToDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(directory, "Demo.dll"), "binary");
    }

    private static void WriteJournal(string transactionRoot, object journal)
    {
        Directory.CreateDirectory(transactionRoot);
        File.WriteAllText(Path.Combine(transactionRoot, "journal.json"), JsonSerializer.Serialize(journal));
    }

    [Fact]
    public void LegacyVersionedJournalWithoutDigests_PreservesBothCopiesInsteadOfDeletingBackup()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var destination = root.Dir(Path.Combine("packages", Id));
        var backup = Path.Combine(root.Transactions, "backup-old");
        var workspace = Path.Combine(root.Transactions, "stage-old");
        var staging = Path.Combine(workspace, "demo");
        WriteZipToDirectory(destination);
        WriteZipToDirectory(backup);
        File.WriteAllText(Path.Combine(destination, "package.json"),
            Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(destination, "new-marker.txt"), "unverified-new");
        File.WriteAllText(Path.Combine(backup, "old-marker.txt"), "only-old-copy");
        // 旧日志记录版本号，却没有新候选/旧版本内容摘要；单靠清单版本与 ID 不能证明两份完整。
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            Version = "2.0.0",
            StagingDirectory = staging,
            WorkspaceDirectory = workspace,
            Destination = destination,
            PreviousRoot = destination,
            BackupDirectory = backup,
            HadExisting = true,
        });

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.True(File.Exists(Path.Combine(backup, "old-marker.txt")), "旧备份在缺少摘要证据时被恢复器删除了。");
        Assert.Contains(report.Errors, item => item.Contains("摘要", StringComparison.Ordinal) && item.Contains("证据不足", StringComparison.Ordinal));
        Assert.Contains(Id, report.UnresolvedPackageIds);
        Assert.Contains(Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar), report.UnresolvedRoots);
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.Equal("only-old-copy", File.ReadAllText(Path.Combine(backup, "old-marker.txt")));
        Assert.Equal("unverified-new", File.ReadAllText(Path.Combine(destination, "new-marker.txt")));
        Assert.Empty(report.Recovered);
    }

    [Fact]
    public void Recovery_DigestMismatchFromAddedEmptyDirectory_PreservesNewAndOldBackup()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        var installed = store.Stage(v1, root.Packages, root.Transactions);
        store.CommitInstall(installed, root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        FileStream? backupLock = null;
        var hooks = new PluginPackageStoreHooks();
        hooks.MoveDirectory = (source, destination) =>
        {
            Directory.Move(source, destination);
            if (backupLock is null)
                backupLock = new FileStream(Path.Combine(destination, "package.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        };
        var committing = new PluginPackageStore(null, null, hooks);
        var receipt = committing.CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id));
        backupLock!.Dispose();
        backupLock = null;
        Assert.True(receipt.Replaced);
        Assert.True(receipt.CleanupPending);
        var destination = Path.Combine(root.Packages, Id);
        var backup = Assert.Single(Directory.GetDirectories(root.Transactions), item => Path.GetFileName(item).StartsWith("backup-", StringComparison.Ordinal));
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        Directory.CreateDirectory(Path.Combine(destination, "empty-runtime-state"));

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.True(Directory.Exists(Path.Combine(destination, "empty-runtime-state")));
        Assert.True(File.Exists(Path.Combine(backup, "package.json")), "目标摘要漏掉新增空目录，恢复器误以为仍是同一新版本并删了旧备份。");
        Assert.True(File.Exists(journalPath));
        Assert.Contains(report.Errors, item => item.Contains("摘要", StringComparison.Ordinal));
        Assert.Contains(Id, report.UnresolvedPackageIds);
        Assert.Empty(report.Recovered);
    }

    [Fact]
    public void DirectoryDigestV2_RecordsJunctionTargetWithoutFollowingOrReadingOutsideContent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TempRoot();
        var package = root.Dir("package");
        WriteZipToDirectory(package);
        var outside = root.Dir("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "outside.dat"), "external-v1");
        var link = Path.Combine(package, "linked-cache");
        CreateJunction(link, outside);
        try
        {
            var digest = ComputeDirectoryDigestForTest(package);

            // 更改链接目标里的文件/新增文件不属于插件目录内容，不跟随读取也不能改变包摘要。
            File.WriteAllText(Path.Combine(outside, "outside.dat"), "external-v2-longer");
            File.WriteAllBytes(Path.Combine(outside, "outside-extra.bin"), [1, 2, 3, 4]);
            Assert.Equal(digest, ComputeDirectoryDigestForTest(package));
            Assert.True(File.Exists(Path.Combine(outside, "outside-extra.bin")));

            // 重新指向另一目录时链接本身的元数据已变化，即使两端文件相同也必须改变摘要。
            var secondOutside = root.Dir("outside-two");
            Directory.CreateDirectory(secondOutside);
            File.WriteAllText(Path.Combine(secondOutside, "outside.dat"), "external-v1");
            Directory.Delete(link);
            CreateJunction(link, secondOutside);
            Assert.NotEqual(digest, ComputeDirectoryDigestForTest(package));
            Assert.True(File.Exists(Path.Combine(secondOutside, "outside.dat")));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    private static string ComputeDirectoryDigestForTest(string directory) =>
        (string)typeof(PluginPackageStore).GetMethod("ComputeDirectoryDigest",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [directory])!;

    [Fact]
    public void Recovery_AfterOldMovedBeforeNewMove_DamagedUncommittedCandidateDoesNotBlockVerifiedBackupRollback()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var v1 = root.File("v1.zip");
        WriteZip(v1, ("package.json", Manifest), ("Demo.dll", "binary-v1"), ("data.txt", "v1"));
        store.CommitInstall(store.Stage(v1, root.Packages, root.Transactions), root.Packages, root.Transactions);
        var v2 = root.File("v2.zip");
        WriteZip(v2, ("package.json", Manifest.Replace("\"version\": \"1.0.0\"", "\"version\": \"2.0.0\"", StringComparison.Ordinal)), ("Demo.dll", "binary-v2"), ("data.txt", "v2"));
        var staged = store.Stage(v2, root.Packages, root.Transactions);
        var calls = 0;
        var hooks = new PluginPackageStoreHooks
        {
            MoveDirectory = (source, destination) =>
            {
                calls++;
                if (calls == 2) throw new InvalidOperationException("模拟旧包已改名备份、新包尚未移入时进程消失");
                Directory.Move(source, destination);
            },
        };
        Assert.Throws<InvalidOperationException>(() => new PluginPackageStore(null, null, hooks).CommitInstall(staged, root.Packages, root.Transactions, Path.Combine(root.Packages, Id)));
        var destination = Path.Combine(root.Packages, Id);
        var backup = Assert.Single(Directory.GetDirectories(root.Transactions), item => Path.GetFileName(item).StartsWith("backup-", StringComparison.Ordinal));
        var journalPath = Path.Combine(root.Transactions, "journal.json");
        Assert.False(Directory.Exists(destination));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(backup, "Demo.dll")));
        // 新候选尚未提交；模拟它中途损坏/部分删除，只剩非清单数据文件。旧备份仍完整且严格匹配journal旧摘要。
        File.Delete(Path.Combine(staged.StagingDirectory, "package.json"));
        File.Delete(Path.Combine(staged.StagingDirectory, "Demo.dll"));
        File.WriteAllText(Path.Combine(staged.StagingDirectory, "data.txt"), "partial-candidate");
        var oldDigestBefore = ComputeDirectoryDigestForTest(backup);

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.Empty(report.Errors);
        Assert.NotEmpty(report.RolledBack);
        Assert.Empty(report.UnresolvedPackageIds);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(destination, "data.txt")));
        Assert.Equal("binary-v1", File.ReadAllText(Path.Combine(destination, "Demo.dll")));
        Assert.Equal(oldDigestBefore, ComputeDirectoryDigestForTest(destination));
        Assert.False(Directory.Exists(backup));
        Assert.False(Directory.Exists(staged.WorkspaceDirectory));
        Assert.False(File.Exists(journalPath));
    }

    // 逐字来自r33历史任务补丁里的旧ComputeDirectoryDigest，仅供构造升级前已持久化的真实格式摘要。
    private static string ComputeDirectoryDigestV1ForTest(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.Ordinal)
            .Concat(Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly).SelectMany(child =>
                Directory.EnumerateFiles(child, "*", SearchOption.AllDirectories))).OrderBy(path => Path.GetRelativePath(directory, path), StringComparer.Ordinal).ToArray();
        foreach (var file in files)
        {
            var relative = Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, file).Replace('\\', '/'));
            hash.AppendData(BitConverter.GetBytes(relative.Length));
            hash.AppendData(relative);
            var info = new FileInfo(file);
            hash.AppendData(BitConverter.GetBytes(info.Length));
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[81920];
            int read;
            long total = 0;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }
            if (total != info.Length) throw new IOException("插件目录摘要在读取期间发生变化：" + file);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void CreateJunction(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(link);
        start.ArgumentList.Add(target);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "无法创建真实 NTFS junction：" + output);
    }

    [Fact]
    public void FailedLegacyStagingRecovery_RegistersUnresolvedIdAndRootForHostDiscoveryGate()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var leftover = root.Dir(Path.Combine("packages", Id + ".staging-abcdef"));
        WriteZipToDirectory(leftover);
        // 恢复目标不可作为目录创建，使这次真实遗留暂存的移动/隔离失败；源目录必须保留且可供发现服务扫描到。
        File.WriteAllText(root.Transactions, "not-a-directory");
        try
        {
            var report = store.Recover(root.Packages, root.Transactions);

            Assert.Contains(report.Errors, item => item.Contains("处理遗留暂存目录失败", StringComparison.Ordinal));
            Assert.True(Directory.Exists(leftover));
            Assert.True(File.Exists(Path.Combine(leftover, "package.json")));
            Assert.Contains(Id, report.UnresolvedPackageIds);
            Assert.Contains(Path.GetFullPath(leftover).TrimEnd(Path.DirectorySeparatorChar), report.UnresolvedRoots);
        }
        finally
        {
            File.Delete(root.Transactions);
        }
    }

    [Fact]
    public void LegacyMarkerOnlyJournal_DestinationWithoutManifestButBackupValid_PreservesOldBackupAndReportsUnresolved()
    {
        using var root = new TempRoot();
        var store = NewStore();
        var destination = root.Dir(Path.Combine("packages", Id));
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "replacement-marker.txt"), "unverified-new");
        var backup = Path.Combine(root.Transactions, "backup-old");
        WriteZipToDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "old-only.txt"), "only-copy-of-old-data");
        var workspace = Path.Combine(root.Transactions, "stage-gone");
        WriteJournal(root.Transactions, new
        {
            Operation = "install",
            PackageId = Id,
            StagingDirectory = Path.Combine(workspace, "candidate"),
            WorkspaceDirectory = workspace,
            Destination = destination,
            PreviousRoot = destination,
            BackupDirectory = backup,
            HadExisting = true,
        });

        var report = store.Recover(root.Packages, root.Transactions);

        Assert.True(File.Exists(Path.Combine(backup, "old-only.txt")), "目标缺清单而旧备份完整时，恢复器删除了旧备份的独有数据。");
        Assert.True(File.Exists(Path.Combine(backup, "package.json")));
        Assert.Equal("only-copy-of-old-data", File.ReadAllText(Path.Combine(backup, "old-only.txt")));
        Assert.Equal("unverified-new", File.ReadAllText(Path.Combine(destination, "replacement-marker.txt")));
        Assert.True(File.Exists(Path.Combine(root.Transactions, "journal.json")));
        Assert.NotEmpty(report.Errors);
        Assert.Contains(Id, report.UnresolvedPackageIds);
        Assert.Contains(Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar), report.UnresolvedRoots);
        Assert.DoesNotContain(report.Cleaned, item => item.Contains("已清理旧版本备份", StringComparison.Ordinal));
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ExusiAI.Tests", "plugin-store-" + Guid.NewGuid().ToString("N"));
        public string Packages => Path + System.IO.Path.DirectorySeparatorChar + "packages";
        public string Transactions => Path + System.IO.Path.DirectorySeparatorChar + "plugin-txn";
        public TempRoot() => Directory.CreateDirectory(Path);
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public string Dir(string relative) => System.IO.Path.Combine(Path, relative);
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }
}
