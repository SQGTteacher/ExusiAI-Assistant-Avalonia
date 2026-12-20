using System.Text.Json;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class SubjectManagementTests
{
    private const string ValidCustomId = "custom-a1b2c3d4";

    private static BoardSettings NewSettings()
    {
        var settings = new BoardSettings();
        settings.Normalize();
        return settings;
    }

    [Fact]
    public void OldSettingsWithoutSubjectFieldsLoadWithDefaults()
    {
        var settings = JsonSerializer.Deserialize<BoardSettings>("{}");
        Assert.NotNull(settings);
        settings!.Normalize();

        Assert.Empty(settings.CustomSubjects);
        Assert.Empty(settings.SubjectNames);
        Assert.Equal(9, SubjectCatalog.Resolve(settings).Count);
        Assert.Equal("语文", SubjectCatalog.DisplayName(settings, "chinese"));
        Assert.Equal(["chinese", "math", "english", "physics", "chemistry", "biology"], settings.VisibleSubjects);
    }

    [Fact]
    public void SubjectSettingsRoundTrip()
    {
        var settings = NewSettings();
        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", "语文阅读", out var error), error);
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var id, out error), error);
        settings.EnabledSubjects.Remove("biology");
        settings.EnabledSubjects.Add(id);
        settings.Normalize();

        var back = JsonSerializer.Deserialize<BoardSettings>(JsonSerializer.Serialize(settings))!;
        back.Normalize();

        Assert.Equal("语文阅读", SubjectCatalog.DisplayName(back, "chinese"));
        Assert.Contains(back.CustomSubjects, subject => subject.Id == id && subject.Name == "编程");
        Assert.Equal("编程", SubjectCatalog.DisplayName(back, id));
        Assert.Contains(id, back.VisibleSubjects);
    }

    [Fact]
    public void NormalizeDropsStructurallyInvalidSubjectData()
    {
        var settings = new BoardSettings
        {
            SubjectNames = new Dictionary<string, string>
            {
                ["chinese"] = " 语文阅读 ",
                ["math"] = "   ",
                ["english"] = new string('英', 13),
                ["astronomy"] = "天文",
                ["physics"] = "物理",
            },
            CustomSubjects =
            [
                new CustomSubject { Id = ValidCustomId, Name = " 编程 " },
                new CustomSubject { Id = "math", Name = "数学2" },
                new CustomSubject { Id = "custom-ABC12345", Name = "大写ID" },
                new CustomSubject { Id = "custom-12345678", Name = "" },
                new CustomSubject { Id = "custom-12345678", Name = new string('长', 13) },
                new CustomSubject { Id = ValidCustomId, Name = "重复ID" },
                null!,
            ],
        };

        settings.Normalize();

        Assert.Equal("语文阅读", settings.SubjectNames["chinese"]);
        Assert.False(settings.SubjectNames.ContainsKey("math"));
        Assert.False(settings.SubjectNames.ContainsKey("english"));
        Assert.False(settings.SubjectNames.ContainsKey("astronomy"));
        Assert.False(settings.SubjectNames.ContainsKey("physics"));
        Assert.Single(settings.CustomSubjects);
        Assert.Equal(ValidCustomId, settings.CustomSubjects[0].Id);
        Assert.Equal("编程", settings.CustomSubjects[0].Name);
    }

    [Fact]
    public void NormalizeOrdersBuiltinsThenCustomsAndClampsSix()
    {
        var settings = NewSettings();
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var first, out _));
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "心理", out var second, out _));
        settings.EnabledSubjects = [second, "biology", first, "chinese", "math", "english", "physics", "chemistry", "unknown", first];
        settings.Normalize();

        Assert.Equal(["chinese", "math", "english", "physics", "chemistry", "biology"], settings.EnabledSubjects);
        Assert.DoesNotContain(first, settings.EnabledSubjects);

        settings.EnabledSubjects = [second, first, "chinese"];
        settings.Normalize();
        Assert.Equal(["chinese", first, second], settings.EnabledSubjects);
    }

    [Fact]
    public void RenamingBuiltinKeepsEntriesAndIds()
    {
        var settings = NewSettings();
        var date = new DateOnly(2026, 3, 14);
        var day = HomeworkDay.Create(date, "高一（3）班", settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs.Add(new RichRun { Text = "背诵《劝学》" });

        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", "语文阅读", out var error), error);
        settings.Normalize();
        day.EnsureEntries(settings.VisibleSubjects);

        Assert.Equal("语文阅读", SubjectCatalog.DisplayName(settings, "chinese"));
        Assert.Equal("语文阅读", SubjectCatalog.Resolve(settings).Single(subject => subject.Id == "chinese").Name);
        Assert.Equal(["chinese", "math", "english", "physics", "chemistry", "biology"], settings.VisibleSubjects);
        Assert.Equal("背诵《劝学》", day.Entry("chinese")!.PlainText);
        Assert.Equal(6, day.Entries.Count);
    }

    [Fact]
    public void RenameRejectsDuplicatesAndOverlongNames()
    {
        var settings = NewSettings();

        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", "语文阅读", out _));
        Assert.False(SubjectCatalog.TryRenameSubject(settings, "chinese", "数学", out var error));
        Assert.Contains("同名", error);
        Assert.False(SubjectCatalog.TryRenameSubject(settings, "math", "语文阅读", out error));
        Assert.Contains("同名", error);
        Assert.False(SubjectCatalog.TryRenameSubject(settings, "chinese", new string('语', 13), out _));
        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", new string('语', 12), out error), error);
        Assert.Equal(new string('语', 12), SubjectCatalog.DisplayName(settings, "chinese"));
        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", "", out error), error);
        Assert.Equal("语文", SubjectCatalog.DisplayName(settings, "chinese"));
        Assert.False(SubjectCatalog.TryRenameSubject(settings, "astronomy", "天文", out _));

        Assert.True(SubjectCatalog.TryRenameSubject(settings, "english", "English", out error), error);
        Assert.False(SubjectCatalog.TryRenameSubject(settings, "physics", "english", out error));
        Assert.Contains("同名", error);

        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var customId, out error), error);
        Assert.False(SubjectCatalog.TryRenameSubject(settings, customId, "   ", out error));
        Assert.Contains("不能为空", error);
        Assert.False(SubjectCatalog.TryRenameSubject(settings, customId, "语文", out error));
        Assert.Contains("同名", error);
        Assert.True(SubjectCatalog.TryRenameSubject(settings, customId, "信息科技", out error), error);
        Assert.Equal("信息科技", SubjectCatalog.DisplayName(settings, customId));
    }

    [Fact]
    public void RestoringDefaultNameIsRejectedWhenAnotherSubjectUsesIt()
    {
        var settings = NewSettings();
        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", "阅读", out _));
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "语文", out var customId, out var error), error);

        Assert.False(SubjectCatalog.TryRenameSubject(settings, "chinese", "", out error));
        Assert.Contains("同名", error);
        Assert.Equal("阅读", SubjectCatalog.DisplayName(settings, "chinese"));
        Assert.Equal("语文", SubjectCatalog.DisplayName(settings, customId));

        Assert.True(SubjectCatalog.TryRemoveCustomSubject(settings, customId, out error), error);
        Assert.True(SubjectCatalog.TryRenameSubject(settings, "chinese", "  ", out error), error);
        Assert.Equal("语文", SubjectCatalog.DisplayName(settings, "chinese"));
        Assert.False(settings.SubjectNames.ContainsKey("chinese"));
    }

    [Fact]
    public void AddCustomSubjectValidatesAndPreservesEnabledList()
    {
        var settings = NewSettings();
        var before = settings.VisibleSubjects.ToArray();

        Assert.False(SubjectCatalog.TryAddCustomSubject(settings, "   ", out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(SubjectCatalog.TryAddCustomSubject(settings, new string('编', 13), out _, out _));
        Assert.False(SubjectCatalog.TryAddCustomSubject(settings, "数学", out _, out error));
        Assert.Contains("同名", error);

        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "  编程  ", out var id, out error), error);
        Assert.Matches("^custom-[0-9a-f]{8}$", id);
        Assert.Equal("编程", settings.CustomSubjects.Single().Name);
        Assert.Equal(before, settings.VisibleSubjects.ToArray());

        Assert.False(SubjectCatalog.TryAddCustomSubject(settings, "编程", out _, out error));
        Assert.Contains("同名", error);
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "心理", out var otherId, out error), error);
        Assert.NotEqual(id, otherId);

        Assert.True(SubjectCatalog.TryRenameSubject(settings, "english", "English", out error), error);
        Assert.False(SubjectCatalog.TryAddCustomSubject(settings, "english", out _, out error));
        Assert.Contains("同名", error);
    }

    [Fact]
    public void CustomSubjectCountsAgainstSixEnabledLimit()
    {
        var settings = NewSettings();
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var id, out _));

        settings.EnabledSubjects = [.. settings.EnabledSubjects, id];
        settings.Normalize();
        Assert.Equal(6, settings.VisibleSubjects.Count);
        Assert.DoesNotContain(id, settings.VisibleSubjects);

        settings.EnabledSubjects.Remove("biology");
        settings.EnabledSubjects.Add(id);
        settings.Normalize();
        Assert.Equal(6, settings.VisibleSubjects.Count);
        Assert.Contains(id, settings.VisibleSubjects);
        Assert.Contains(id, settings.EnabledSubjects);
    }

    [Fact]
    public void RemovingCustomSubjectKeepsHistoricalEntries()
    {
        var settings = NewSettings();
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var id, out _));
        settings.EnabledSubjects.Remove("biology");
        settings.EnabledSubjects.Add(id);
        settings.Normalize();
        var day = HomeworkDay.Create(new DateOnly(2026, 3, 14), string.Empty, settings.VisibleSubjects, settings.Template);
        day.Entry(id)!.Runs.Add(new RichRun { Text = "完成 Python 练习" });

        Assert.False(SubjectCatalog.TryRemoveCustomSubject(settings, "chinese", out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(SubjectCatalog.TryRemoveCustomSubject(settings, "custom-deadbeef", out _));

        Assert.True(SubjectCatalog.TryRemoveCustomSubject(settings, id, out error), error);
        settings.Normalize();
        day.EnsureEntries(settings.VisibleSubjects);

        Assert.DoesNotContain(settings.CustomSubjects, subject => subject.Id == id);
        Assert.DoesNotContain(id, settings.VisibleSubjects);
        Assert.NotNull(day.Entry(id));
        Assert.Equal("完成 Python 练习", day.Entry(id)!.PlainText);
        Assert.Equal(1, day.Entries.Count(entry => entry.SubjectId == id));

        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var readded, out _));
        Assert.NotEqual(id, readded);
        Assert.Matches("^custom-[0-9a-f]{8}$", readded);
    }

    [Fact]
    public void VisibleSubjectsAcceptsCustomIdsAndDropsUnknown()
    {
        var settings = NewSettings();
        Assert.True(SubjectCatalog.TryAddCustomSubject(settings, "编程", out var id, out _));
        settings.EnabledSubjects = ["unknown", id, "chinese", id, "math"];
        settings.Normalize();

        Assert.Equal(["chinese", "math", id], settings.VisibleSubjects);
        Assert.True(SubjectCatalog.IsKnown(settings, id));
        Assert.False(SubjectCatalog.IsKnown(settings, "unknown"));
        Assert.False(SubjectCatalog.IsKnown("unknown"));
        Assert.NotNull(SubjectCatalog.Find(settings, id));
        Assert.Equal("unknown", SubjectCatalog.DisplayName(settings, "unknown"));
    }
}