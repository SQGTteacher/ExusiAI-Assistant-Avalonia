using System.Text;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>隔离数据根不得把设置或 fallback 落到默认实例共享的 %TEMP%\ExusiAI。</summary>
[Collection("HostProcessEnvironment")]
public sealed class AppSettingsDataRootIsolationTests
{
    [Fact]
    public void ExplicitRootsReadAndWriteTheirOwnSettingsOnly()
    {
        var originalTemp = Environment.GetEnvironmentVariable("TEMP");
        var originalTmp = Environment.GetEnvironmentVariable("TMP");
        var originalRoot = Environment.GetEnvironmentVariable(AppPaths.DataRootVariable);
        // 测试子进程的 %TEMP% 可能受 ACL 限制；在本次测试输出目录下造一个隔离的“机器临时目录”。
        var baseTemp = AppContext.BaseDirectory;
        var sandbox = Path.Combine(baseTemp, "exu-root-tests-" + Guid.NewGuid().ToString("N"));
        var fakeMachineTemp = Path.Combine(sandbox, "machine-temp");
        var sharedFallback = Path.Combine(fakeMachineTemp, "ExusiAI");
        var sharedSettings = Path.Combine(sharedFallback, "settings.json");
        var rootA = Path.Combine(sandbox, "root-a");
        var rootB = Path.Combine(sandbox, "root-b");
        var rootC = Path.Combine(sandbox, "root-c");
        Directory.CreateDirectory(sharedFallback);
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(rootC);

        // 模拟旧版默认 instance 留下的共享 fallback；它比任何隔离根的新文件都“新”。
        var sharedJson = "{\n  \"Theme\": \"shared-fallback\",\n  \"Width\": 777\n}\n";
        File.WriteAllText(sharedSettings, sharedJson, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(sharedSettings, DateTime.UtcNow.AddHours(1));
        var sharedBytes = File.ReadAllBytes(sharedSettings);

        try
        {
            Environment.SetEnvironmentVariable("TEMP", fakeMachineTemp);
            Environment.SetEnvironmentVariable("TMP", fakeMachineTemp);
            Assert.Equal(fakeMachineTemp, Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), ignoreCase: true);
            Assert.Equal(Path.Combine(sharedFallback, "logs"), DataRootFallback.GetLogsDirectory());

            // 根 A：共享 fallback 再新也不能被读入；Directories 不得包含真实共享目录。
            Environment.SetEnvironmentVariable(AppPaths.DataRootVariable, rootA);
            AppSettingsStore.ResetForTests();
            Assert.DoesNotContain(AppSettingsStore.Directories, directory =>
                string.Equals(directory, sharedFallback, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(Path.Combine(rootA, DataRootFallback.DirectoryName, "logs"), DataRootFallback.GetLogsDirectory());
            Assert.Contains(Path.Combine(rootA, DataRootFallback.DirectoryName), AppSettingsStore.Directories);
            var a = AppSettingsStore.Load();
            Assert.Equal("dark", a.Theme);
            Assert.Null(AppSettingsStore.LoadedFrom);
            a.Theme = "root-a";
            Assert.True(AppSettingsStore.TrySave(a, out var errorA), errorA);
            Assert.True(File.Exists(Path.Combine(rootA, "settings.json")));
            Assert.Equal(sharedBytes, File.ReadAllBytes(sharedSettings));

            // 根 B 看不到 A 的设置，也不能以共享 fallback 覆盖它。
            Environment.SetEnvironmentVariable(AppPaths.DataRootVariable, rootB);
            AppSettingsStore.ResetForTests();
            var b = AppSettingsStore.Load();
            Assert.Equal("dark", b.Theme);
            b.Theme = "root-b";
            Assert.True(AppSettingsStore.TrySave(b, out var errorB), errorB);
            var savedA = File.ReadAllText(Path.Combine(rootA, "settings.json"));
            Assert.Contains("root-a", savedA);
            Assert.Contains("root-b", File.ReadAllText(Path.Combine(rootB, "settings.json")));
            Assert.DoesNotContain("root-b", savedA);
            Assert.Equal(sharedBytes, File.ReadAllBytes(sharedSettings));

            // 主路径写失败时（这里用同名目录占位制造失败），只能退到这个根内的 fallback。
            Environment.SetEnvironmentVariable(AppPaths.DataRootVariable, rootC);
            AppSettingsStore.ResetForTests();
            Directory.CreateDirectory(Path.Combine(rootC, "settings.json"));
            var c = new AppSettings { Theme = "root-c-fallback" };
            Assert.True(AppSettingsStore.TrySave(c, out var errorC), errorC);
            var fallbackFile = Path.Combine(rootC, DataRootFallback.DirectoryName, "settings.json");
            Assert.True(File.Exists(fallbackFile));
            Assert.Contains("root-c-fallback", File.ReadAllText(fallbackFile));
            Assert.Equal(sharedBytes, File.ReadAllBytes(sharedSettings));

            // 根内 fallback 同时也是后续读取来源，不会回退到共享文件。
            AppSettingsStore.ResetForTests();
            var reloaded = AppSettingsStore.Load();
            Assert.Equal("root-c-fallback", reloaded.Theme);
            Assert.Equal(fallbackFile, AppSettingsStore.LoadedFrom);
            Assert.True(AppSettingsStore.IsUsingFallback);

            // 临时清理只碰本应用 GUID 命名且超过一天的崩溃残留，不碰正在写的文件或用户同名文件。
            var oldOwned = Path.Combine(rootC, "settings.json." + new string('a', 32) + ".tmp");
            var recentOwned = Path.Combine(rootC, "settings.json." + new string('b', 32) + ".tmp");
            var unrelated = Path.Combine(rootC, "settings.json.user.tmp");
            File.WriteAllText(oldOwned, "old"); File.WriteAllText(recentOwned, "recent"); File.WriteAllText(unrelated, "user");
            File.SetLastWriteTimeUtc(oldOwned, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));
            AppSettingsStore.ResetForTests();
            Assert.Equal("root-c-fallback", AppSettingsStore.Load().Theme);
            Assert.False(File.Exists(oldOwned));
            Assert.True(File.Exists(recentOwned));
            Assert.True(File.Exists(unrelated));

            // 主目录恢复后从临时副本迁移回主目录，并清理本应用旧回退副本。
            Directory.Delete(Path.Combine(rootC, "settings.json"));
            AppSettingsStore.ResetForTests();
            Assert.Equal("root-c-fallback", AppSettingsStore.Load().Theme);
            Assert.Equal(Path.Combine(rootC, "settings.json"), AppSettingsStore.LoadedFrom);
            Assert.False(AppSettingsStore.IsUsingFallback);
            Assert.True(File.Exists(Path.Combine(rootC, "settings.json")));
            Assert.False(File.Exists(fallbackFile));
        }
        finally
        {
            AppSettingsStore.ResetForTests();
            Environment.SetEnvironmentVariable("TEMP", originalTemp);
            Environment.SetEnvironmentVariable("TMP", originalTmp);
            Environment.SetEnvironmentVariable(AppPaths.DataRootVariable, originalRoot);
            try
            {
                Directory.Delete(sandbox, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
