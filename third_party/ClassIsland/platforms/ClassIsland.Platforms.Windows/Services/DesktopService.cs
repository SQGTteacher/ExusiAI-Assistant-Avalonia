using ClassIsland.Core;
using ClassIsland.Helpers;
using ClassIsland.Platforms.Abstraction.Services;
using WindowsShortcutFactory;

namespace ClassIsland.Platform.Windows.Services;

public class DesktopService : IDesktopService
{
    private static string StartupFolder => Environment.GetFolderPath(Environment.SpecialFolder.Startup);

    // ClassIsland 在 ExusiAI 里是插件，开机启动项应该挂在宿主（ExusiAI）上，
    // 否则会单独再拉起一个 ClassIsland 进程。
    private static string AutoStartShortcutPath => Path.Combine(StartupFolder, "ExusiAI.lnk");

    private static string LegacyShortcutPath => Path.Combine(StartupFolder, "ClassIsland.lnk");

    public bool IsAutoStartEnabled
    {
        get => File.Exists(AutoStartShortcutPath);
        set
        {
            if (value)
            {
                using var shortcut = new WindowsShortcut();
                shortcut.Path = AppBase.ExecutingEntrance;
                shortcut.Arguments = "--autostartup";
                shortcut.WorkingDirectory = Path.GetDirectoryName(AppBase.ExecutingEntrance);
                shortcut.Save(AutoStartShortcutPath);

                // 迁移：旧版本把同一个启动项写成 ClassIsland.lnk，留着会重复启动。
                if (File.Exists(LegacyShortcutPath))
                {
                    File.Delete(LegacyShortcutPath);
                }
            }
            else
            {
                File.Delete(AutoStartShortcutPath);
            }
        }
    }
    public bool IsUrlSchemeRegistered{
        get => UriProtocolRegisterHelper.IsRegistered();
        set
        {
            if (value)
            {
                UriProtocolRegisterHelper.Register();
            }
            else
            {
                UriProtocolRegisterHelper.UnRegister();
            }
        }
    }
}