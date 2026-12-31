using System.IO;
using ExusiAI.Plugin.RollCall;

namespace ExusiAI.Extension.Runtime.Tests;

/// <summary>
/// 回归测试：设置 EXUSIAI_DATA_ROOT 做隔离验收/便携部署时，点名插件的名单读写
/// 不得落到真实用户的 %LOCALAPPDATA% 目录，必须与宿主 AppPaths 共用同一套覆盖约定。
/// 第一个目录是唯一自动写入位置；第二个只作旧版遗留副本的只读恢复候选。
/// </summary>
public sealed class RollCallDataRootTests
{
    [Fact]
    public void ResolveDirectories_UsesOverrideRootForBothPersistencePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "rollcall-root-" + Guid.NewGuid().ToString("N"));

        var directories = RollCallStore.ResolveDirectories(root, @"C:\Users\someone\AppData\Local", @"C:\Users\someone\AppData\Local\Temp");

        Assert.Equal(Path.Combine(root, "plugin-data", "exusiai.roll-call"), directories[0]);
        Assert.Equal(Path.Combine(root, "temp", "exusiai.roll-call"), directories[1]);
    }

    [Fact]
    public void ResolveDirectories_FallsBackToLocalAppDataWhenNoOverride()
    {
        var local = Path.Combine(Path.GetTempPath(), "rollcall-local-" + Guid.NewGuid().ToString("N"));
        var temp = Path.Combine(Path.GetTempPath(), "rollcall-temp-" + Guid.NewGuid().ToString("N"));

        var directories = RollCallStore.ResolveDirectories(null, local, temp);

        Assert.Equal(Path.Combine(local, "ExusiAI", "plugin-data", "exusiai.roll-call"), directories[0]);
        Assert.Equal(Path.Combine(temp, "ExusiAI", "exusiai.roll-call"), directories[1]);
    }

    [Fact]
    public void ResolveDirectories_TreatsBlankOverrideAsUnset()
    {
        var local = Path.Combine(Path.GetTempPath(), "rollcall-local-" + Guid.NewGuid().ToString("N"));
        var temp = Path.Combine(Path.GetTempPath(), "rollcall-temp-" + Guid.NewGuid().ToString("N"));

        var directories = RollCallStore.ResolveDirectories("   ", local, temp);

        Assert.Equal(Path.Combine(local, "ExusiAI", "plugin-data", "exusiai.roll-call"), directories[0]);
        Assert.Equal(Path.Combine(temp, "ExusiAI", "exusiai.roll-call"), directories[1]);
    }
}
