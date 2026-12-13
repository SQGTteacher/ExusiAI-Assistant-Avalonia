namespace ExusiAI.Plugin.ClassIsland;

/// <summary>
/// 与宿主内嵌的 ClassIsland 交互。宿主的 App 继承自 <see cref="global::ClassIsland.App"/>，
/// 所以这里直接走 ClassIsland 的公共入口读写设置与主窗口，不自己启动第二份运行时。
/// </summary>
internal static class ClassIslandBridge
{
    internal static bool TryGetIslandVisible(out bool visible)
    {
        visible = false;
        try
        {
            if (global::ClassIsland.Core.AppBase.Current is not global::ClassIsland.App app)
            {
                return false;
            }

            visible = app.MainWindow is { IsVisible: true };
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool SetIslandVisible(bool visible)
    {
        try
        {
            if (global::ClassIsland.Core.AppBase.Current is not global::ClassIsland.App app)
            {
                return false;
            }

            // 设置要保持同步：ClassIsland 的组件渲染与托盘菜单都读这个值。
            app.Settings.IsMainWindowVisible = visible;

            // 嵌入模式下主窗口不会跟随设置自动显隐（原版是用户手动点托盘菜单切换），
            // 所以这里显式 Show/Hide，"隐藏信息岛"才会立刻生效。
            if (app.MainWindow is { } window)
            {
                if (visible)
                {
                    window.Show();
                }
                else
                {
                    window.Hide();
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
