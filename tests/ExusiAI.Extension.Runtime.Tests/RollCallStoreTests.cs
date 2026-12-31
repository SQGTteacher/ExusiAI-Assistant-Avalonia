using System.Text.Json;
using ExusiAI.Plugin.RollCall;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class RollCallStoreTests
{
    [Fact]
    public async Task SaveThenLoadRoundTripsKeysIdentityRevisionAndNeverWritesRecoveryDirectory()
    {
        var root = RollCallTestData.NewRoot("rollcall-store");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            var session = new RollCallSession([new("张三", "01", "一班"), new("李四", "02", "一班")]);
            session.DrawNext();
            var expectedKey = session.Current!.Key;
            var document = RollCallTestData.Document(session, "archive-1", 1);

            var saved = await store.SaveAsync(document);

            Assert.True(saved.Success, saved.Error);
            Assert.Null(saved.Warning);
            Assert.True(File.Exists(Path.Combine(primary, "session.json")));
            Assert.False(Directory.Exists(recovery));
            Assert.Empty(Directory.GetFiles(primary, "*.tmp"));

            var loaded = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.Null(loaded.Warning);
            Assert.NotNull(loaded.Snapshot);
            Assert.Equal(1, loaded.Snapshot!.SchemaVersion);
            Assert.Equal("archive-1", loaded.Snapshot.ArchiveId);
            Assert.Equal(1, loaded.Snapshot.Revision);
            Assert.False(loaded.NeedsPrimaryRepair);
            var restored = new RollCallSession(loaded.Snapshot);
            Assert.Equal(expectedKey, restored.Current?.Key);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task NewerRecoveryCopyWinsOverReadableOlderPrimaryButOlderCopyCannotShadow()
    {
        var root = RollCallTestData.NewRoot("rollcall-revision");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var older = RollCallTestData.Document([new("旧甲"), new("旧乙")], "archive-a", 1);
            var newerSession = new RollCallSession([new("新甲")]);
            newerSession.DrawNext();
            var newer = RollCallTestData.Document(newerSession, "archive-a", 2);
            await RollCallTestData.WriteAsync(primary, older);
            await RollCallTestData.WriteAsync(recovery, newer);
            var store = new FileRollCallStore(() => new[] { primary, recovery });

            var loaded = await store.LoadAsync();

            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.NotNull(loaded.Snapshot);
            Assert.Equal(2, loaded.Snapshot!.Revision);
            Assert.Single(loaded.Snapshot.Students);
            Assert.Contains("较新", loaded.Warning);
            Assert.True(loaded.NeedsPrimaryRepair);
            Assert.False(loaded.PreservePrimaryBeforeSave);

            // 反过来：主档修订更新时旧恢复副本不能遮蔽它。
            await RollCallTestData.WriteAsync(primary, newer);
            await RollCallTestData.WriteAsync(recovery, older);
            var second = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, second.Status);
            Assert.Null(second.Warning);
            Assert.Equal(2, second.Snapshot!.Revision);
            Assert.False(second.NeedsPrimaryRepair);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task LegacyPrimaryAndLegacyRecoveryCopyRequireUserChoiceInsteadOfFileOrder()
    {
        var root = RollCallTestData.NewRoot("rollcall-legacy-choice");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var oldSession = new RollCallSession([new("张三", "01", "一班")]);
            oldSession.DrawNext();
            var otherSession = new RollCallSession([new("李四", "02", "二班"), new("王五", "03", "二班")]);
            otherSession.DrawNext();
            var primaryJson = RollCallTestData.Json(oldSession.Snapshot());
            var recoveryJson = RollCallTestData.Json(otherSession.Snapshot());
            await RollCallTestData.WriteTextAsync(primary, primaryJson);
            await RollCallTestData.WriteTextAsync(recovery, recoveryJson);
            var store = new FileRollCallStore(() => new[] { primary, recovery });

            var loaded = await store.LoadAsync();

            Assert.Equal(RollCallLoadStatus.NeedsChoice, loaded.Status);
            Assert.Null(loaded.Snapshot);
            Assert.Contains("选择", loaded.Warning);
            Assert.Equal(2, loaded.Candidates.Count);
            Assert.Equal(RollCallCandidateSource.Primary, loaded.Candidates[0].Source);
            Assert.Equal(RollCallCandidateSource.RecoveryCopy, loaded.Candidates[1].Source);
            Assert.All(loaded.Candidates, candidate => Assert.True(candidate.IsLegacy));
            Assert.All(loaded.Candidates, candidate => Assert.NotEmpty(candidate.Snapshot.Students[0].Key));
            Assert.Contains("旧版存档", loaded.Candidates[0].DisplayText);
            // 读取/判定不得改写任何一份文件。
            Assert.Equal(primaryJson, await File.ReadAllTextAsync(Path.Combine(primary, "session.json")));
            Assert.Equal(recoveryJson, await File.ReadAllTextAsync(Path.Combine(recovery, "session.json")));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task SingleLegacyRecoveryCopyLoadsWithExplicitRecoveryWarning()
    {
        var root = RollCallTestData.NewRoot("rollcall-legacy-recovery");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var legacy = new RollCallSession([new("张三", "01", "一班")]);
            legacy.DrawNext();
            await RollCallTestData.WriteTextAsync(recovery, RollCallTestData.Json(legacy.Snapshot()));
            var store = new FileRollCallStore(() => new[] { primary, recovery });

            var loaded = await store.LoadAsync();

            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.NotNull(loaded.Snapshot);
            Assert.Contains("临时副本", loaded.Warning);
            Assert.True(loaded.NeedsPrimaryRepair);
            Assert.False(loaded.PreservePrimaryBeforeSave);
            var restored = new RollCallSession(loaded.Snapshot!);
            Assert.Equal("张三", restored.Current?.Name);
            Assert.NotEmpty(restored.Students[0].Key);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task CorruptPrimaryWithSameArchiveRecoveryCopyLoadsNewestCopyAndMarksOriginalForPreservation()
    {
        var root = RollCallTestData.NewRoot("rollcall-corrupt-recovery");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            await RollCallTestData.WriteTextAsync(primary, "{broken");
            var session = new RollCallSession([new("甲", "01", "一班")]);
            session.DrawNext();
            await RollCallTestData.WriteAsync(recovery, RollCallTestData.Document(session, "archive-a", 2));
            var store = new FileRollCallStore(() => new[] { primary, recovery });

            var loaded = await store.LoadAsync();

            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.Equal(2, loaded.Snapshot!.Revision);
            Assert.Contains("损坏", loaded.Warning);
            Assert.True(loaded.NeedsPrimaryRepair);
            Assert.True(loaded.PreservePrimaryBeforeSave);
            Assert.Equal("{broken", await File.ReadAllTextAsync(Path.Combine(primary, "session.json")));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task TemporarilyUnavailablePrimaryIsNotTreatedAsMissingAndDoesNotFallBackToOlderCopy()
    {
        var root = RollCallTestData.NewRoot("rollcall-locked");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var older = RollCallTestData.Document([new("旧甲")], "archive-a", 1);
            var newerSession = new RollCallSession([new("新甲")]);
            newerSession.DrawNext();
            var newer = RollCallTestData.Document(newerSession, "archive-a", 2);
            await RollCallTestData.WriteAsync(primary, older);
            await RollCallTestData.WriteAsync(recovery, newer);
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            using (var hold = new FileStream(Path.Combine(primary, "session.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var loaded = await store.LoadAsync();
                Assert.Equal(RollCallLoadStatus.Unavailable, loaded.Status);
                Assert.Null(loaded.Snapshot);
                Assert.Contains("暂时不可用", loaded.Warning);
            }

            var recovered = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, recovered.Status);
            Assert.Equal(2, recovered.Snapshot!.Revision);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Theory]
    [InlineData("{\"Students\":null,\"Events\":[]}")]
    [InlineData("{\"Students\":[],\"Events\":null}")]
    [InlineData("{\"SchemaVersion\":1,\"ArchiveId\":\"a\",\"Revision\":1,\"Students\":[null],\"Events\":[]}")]
    [InlineData("{\"SchemaVersion\":1,\"ArchiveId\":\"a\",\"Revision\":1,\"Students\":[{\"Name\":\"甲\",\"Key\":\"k\",\"Status\":9}],\"Events\":[]}")]
    [InlineData("{\"SchemaVersion\":1,\"ArchiveId\":\"a\",\"Revision\":1,\"Students\":[{\"Name\":\"甲\",\"Key\":\"k\",\"Status\":0},{\"Name\":\"乙\",\"Key\":\"k\",\"Status\":0}],\"Events\":[]}")]
    [InlineData("{\"SchemaVersion\":1,\"ArchiveId\":\"a\",\"Revision\":1,\"Students\":[{\"Name\":\"甲\",\"Key\":\"k\",\"Status\":0}],\"Events\":[{\"Time\":\"2026-01-01T00:00:00+08:00\",\"Name\":\"甲\",\"StudentId\":\"\",\"Status\":1}]}")]
    [InlineData("{\"SchemaVersion\":99,\"ArchiveId\":\"a\",\"Revision\":1,\"Students\":[],\"Events\":[]}")]
    [InlineData("{\"SchemaVersion\":1,\"ArchiveId\":\"\",\"Revision\":1,\"Students\":[],\"Events\":[]}")]
    [InlineData("{\"SchemaVersion\":1,\"ArchiveId\":\"a\",\"Revision\":0,\"Students\":[],\"Events\":[]}")]
    public void ValidatorRejectsNullMembersUnknownStatusesDuplicateKeysAndInvalidMetadata(string json)
    {
        var raw = JsonSerializer.Deserialize<RollCallSnapshot>(json);

        var checkedSnapshot = RollCallDocumentValidator.ValidateAndMigrate(raw);

        Assert.False(checkedSnapshot.IsValid);
        Assert.Null(checkedSnapshot.Snapshot);
        Assert.False(string.IsNullOrWhiteSpace(checkedSnapshot.Problem));
    }

    [Fact]
    public async Task ParseableButInvalidPrimaryReturnsCorruptStatusInsteadOfThrowingOrLookingEmpty()
    {
        var root = RollCallTestData.NewRoot("rollcall-invalid-primary");
        try
        {
            var primary = Path.Combine(root, "primary");
            await RollCallTestData.WriteTextAsync(primary, "{\"Students\":null,\"Events\":[]}");
            var store = new FileRollCallStore(() => new[] { primary });

            var loaded = await store.LoadAsync();

            Assert.Equal(RollCallLoadStatus.Corrupt, loaded.Status);
            Assert.Null(loaded.Snapshot);
            Assert.Contains("主存档无效", loaded.Warning);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task CorruptRecoveryCopyAloneBlocksInsteadOfStartingEmptyAndOverwritingIt()
    {
        var root = RollCallTestData.NewRoot("rollcall-corrupt-recovery-only");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            await RollCallTestData.WriteTextAsync(recovery, "{broken");
            var store = new FileRollCallStore(() => new[] { primary, recovery });

            var loaded = await store.LoadAsync();

            Assert.Equal(RollCallLoadStatus.Corrupt, loaded.Status);
            Assert.Null(loaded.Snapshot);
            Assert.Contains("旧恢复副本无效", loaded.Warning);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public void LegacyEventsWithoutKeysAreBoundOnlyOnUniqueIdentityAndAmbiguousCurrentIsCleared()
    {
        var legacy = new RollCallSnapshot(
            [
                new RollCallStudent("张三", "01", "一班", RollCallStatus.Called),
                new RollCallStudent("李四", "02", "二班", RollCallStatus.Pending),
                new RollCallStudent("李四", "02", "二班", RollCallStatus.Pending),
            ],
            [
                new RollCallEvent(DateTimeOffset.Now, "张三", "01", RollCallStatus.Called),
                new RollCallEvent(DateTimeOffset.Now, "李四", "02", RollCallStatus.Called),
            ],
            "01");

        var checkedSnapshot = RollCallDocumentValidator.ValidateAndMigrate(legacy);

        Assert.True(checkedSnapshot.IsValid, checkedSnapshot.Problem);
        var migrated = checkedSnapshot.Snapshot!;
        Assert.Equal(0, migrated.SchemaVersion);
        Assert.All(migrated.Students, student => Assert.NotEmpty(student.Key));
        Assert.Equal(3, migrated.Students.Select(student => student.Key).Distinct().Count());
        Assert.Equal(migrated.Students[0].Key, migrated.Events[0].StudentKey);
        Assert.Equal(string.Empty, migrated.Events[1].StudentKey);
        Assert.Equal(migrated.Students[0].Key, migrated.CurrentStudentKey);

        var ambiguous = legacy with { CurrentStudentId = "02" };
        var second = RollCallDocumentValidator.ValidateAndMigrate(ambiguous);
        Assert.True(second.IsValid, second.Problem);
        Assert.Null(second.Snapshot!.CurrentStudentKey);
        Assert.Null(second.Snapshot.CurrentStudentId);
    }

    [Fact]
    public async Task SaveRejectsLegacyOrIncompleteMetadataWithoutTouchingDisk()
    {
        var root = RollCallTestData.NewRoot("rollcall-save-metadata");
        try
        {
            var primary = Path.Combine(root, "primary");
            var store = new FileRollCallStore(() => new[] { primary });
            var legacy = new RollCallSession([new("甲")]).Snapshot();
            var missingId = legacy with { SchemaVersion = 1, ArchiveId = "", Revision = 1 };
            var missingRevision = legacy with { SchemaVersion = 1, ArchiveId = "a", Revision = 0 };

            var first = await store.SaveAsync(legacy);
            var second = await store.SaveAsync(missingId);
            var third = await store.SaveAsync(missingRevision);

            Assert.False(first.Success);
            Assert.False(second.Success);
            Assert.False(third.Success);
            Assert.False(Directory.Exists(primary));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task SaveNeverFallsBackToRecoveryDirectoryWhenPrimaryCannotBeCreated()
    {
        var root = RollCallTestData.NewRoot("rollcall-no-temp-fallback");
        try
        {
            var blockedPrimary = Path.Combine(root, "not-a-directory");
            var recovery = Path.Combine(root, "recovery");
            await File.WriteAllTextAsync(blockedPrimary, "x");
            var store = new FileRollCallStore(() => new[] { blockedPrimary, recovery });
            var document = RollCallTestData.Document([new("张三")], "archive-a", 1);

            var result = await store.SaveAsync(document);

            Assert.False(result.Success);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
            Assert.False(Directory.Exists(recovery));
            Assert.Equal("x", await File.ReadAllTextAsync(blockedPrimary));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task FailedReplaceLeavesOriginalPrimaryBytesAndCleansUniqueTempFile()
    {
        var root = RollCallTestData.NewRoot("rollcall-save-failure");
        try
        {
            var primary = Path.Combine(root, "primary");
            var store = new FileRollCallStore(() => new[] { primary });
            var session = new RollCallSession([new("甲"), new("乙")]);
            var first = RollCallTestData.Document(session, "archive-a", 1);
            Assert.True((await store.SaveAsync(first)).Success);
            var path = Path.Combine(primary, "session.json");
            var originalBytes = await File.ReadAllBytesAsync(path);
            session.DrawNext();
            var second = RollCallTestData.Document(session, "archive-a", 2);

            RollCallSaveResult result;
            using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = await store.SaveAsync(second);
            }

            Assert.False(result.Success);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(primary, "*.tmp"));
            var loaded = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Loaded, loaded.Status);
            Assert.Equal(1, loaded.Snapshot!.Revision);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task CanceledSaveKeepsPrimaryAndLeavesNoTempFile()
    {
        var root = RollCallTestData.NewRoot("rollcall-save-cancel");
        try
        {
            var primary = Path.Combine(root, "primary");
            var store = new FileRollCallStore(() => new[] { primary });
            var session = new RollCallSession([new("甲")]);
            Assert.True((await store.SaveAsync(RollCallTestData.Document(session, "archive-a", 1))).Success);
            var path = Path.Combine(primary, "session.json");
            var originalBytes = await File.ReadAllBytesAsync(path);
            session.DrawNext();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SaveAsync(RollCallTestData.Document(session, "archive-a", 2), cancellation.Token));

            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(primary, "*.tmp"));
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }

    [Fact]
    public async Task SuccessfulSaveDeletesObsoleteSameArchiveRecoveryCopySoOldRosterCannotResurrect()
    {
        var root = RollCallTestData.NewRoot("rollcall-cleanup");
        try
        {
            var primary = Path.Combine(root, "primary");
            var recovery = Path.Combine(root, "recovery");
            var older = RollCallTestData.Document([new("旧甲")], "archive-a", 1);
            var session = new RollCallSession([new("新甲"), new("新乙")]);
            session.DrawNext();
            await RollCallTestData.WriteAsync(primary, older);
            await RollCallTestData.WriteAsync(recovery, RollCallTestData.Document(session, "archive-a", 2));
            var store = new FileRollCallStore(() => new[] { primary, recovery });
            Assert.Equal(2, (await store.LoadAsync()).Snapshot!.Revision);

            var saved = await store.SaveAsync(RollCallTestData.Document(session, "archive-a", 3));

            Assert.True(saved.Success, saved.Error);
            Assert.Null(saved.Warning);
            Assert.False(File.Exists(Path.Combine(recovery, "session.json")));
            Assert.Equal(3, (await store.LoadAsync()).Snapshot!.Revision);

            await File.WriteAllTextAsync(Path.Combine(primary, "session.json"), "{broken");
            var afterCorruption = await store.LoadAsync();
            Assert.Equal(RollCallLoadStatus.Corrupt, afterCorruption.Status);
            Assert.Null(afterCorruption.Snapshot);
        }
        finally { RollCallTestData.DeleteRoot(root); }
    }
}
