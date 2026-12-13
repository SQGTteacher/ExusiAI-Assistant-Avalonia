using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// 回归测试：主文件损坏时必须用 .bak 修复主文件本身，而不是只把数据读进内存。
/// 只回退不修复的话，下一次保存的 File.Replace 会把这份损坏的主文件挪成 .bak，
/// 把当前唯一的好副本撞掉——用户数据就此永久丢失。
/// </summary>
public sealed class HomeworkStoreRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-recovery-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    [Fact]
    public void LoadDay_RepairsCorruptMainFileFromBackup()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var date = new DateOnly(2026, 12, 13);
        var day = HomeworkDay.Create(date, settings.ClassName, settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs.Add(new RichRun { Text = "P4-REGRESSION" });

        Assert.True(store.TrySaveDay(day, out var saveError));
        Assert.Null(saveError);

        var path = store.DayPath(date);
        var backupPath = path + ".bak";
        Assert.True(File.Exists(backupPath), "saving must produce a .bak copy");

        // 模拟主文件损坏（截断/非法 JSON），备份保持完好。
        File.WriteAllText(path, "{ this is not valid json");

        var loaded = store.LoadDay(date, settings);
        Assert.Equal("P4-REGRESSION", loaded.Entry("chinese")!.PlainText);

        // 主文件必须已被修好：再读一次不能再依赖 .bak。
        var repaired = File.ReadAllText(path);
        Assert.DoesNotContain("not valid json", repaired);
        Assert.Contains("P4-REGRESSION", repaired);

        // 好备份不允许被损坏内容覆盖。
        var backup = File.ReadAllText(backupPath);
        Assert.DoesNotContain("not valid json", backup);
        Assert.Contains("P4-REGRESSION", backup);
    }

    [Fact]
    public void LoadSettings_RepairsCorruptMainFileFromBackup()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { ClassName = "P4-CLASS" };
        Assert.True(store.TrySaveSettings(settings, out var saveError));
        Assert.Null(saveError);

        var path = Path.Combine(root, "settings.json");
        var backupPath = path + ".bak";
        Assert.True(File.Exists(backupPath), "saving must produce a .bak copy");
        Assert.Contains("P4-CLASS", File.ReadAllText(backupPath));

        File.WriteAllText(path, "{ broken settings json");

        var loaded = store.LoadSettings();
        Assert.Equal("P4-CLASS", loaded.ClassName);

        Assert.DoesNotContain("broken settings json", File.ReadAllText(path));
        Assert.Contains("P4-CLASS", File.ReadAllText(path));
        Assert.DoesNotContain("broken settings json", File.ReadAllText(backupPath));
    }
}
