using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ExusiAI.Extension.Avalonia;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 把 ClassIsland 原版设置窗口的内容整块搬进 ExusiAI 主窗口。
/// 不重写任何设置界面：SettingsWindowNew 的根视觉本来就是普通 Grid，直接复用。
/// 注意：主窗口创建时 ClassIsland 的 DI 容器还没构建（服务在会话启动阶段注册），
/// 所以这里要等容器就绪后再取内容。
/// </summary>
internal sealed class ClassIslandSettingsPage : UserControl
{
    private const int MaxAttempts = 40;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);

    private static Control? embeddedContent;
    private static string? lastError;

    // 搬迁前的现场：离开本页时要原样还回去，否则上游 SettingsWindowNew 单例
    // 会永久只剩一个空壳，从信息岛/托盘再打开设置就只能看到一句说明文字。
    private static Control? upstreamRoot;
    private static Panel? upstreamParent;
    private static int upstreamIndex;
    private static global::ClassIsland.Views.SettingsWindowNew? upstreamWindow;

    // 每次挂载/卸载递增，用作"世代号"：过期的重试回调直接放弃，
    // 避免用户切走页面后回调仍对着已脱离视觉树的实例写 Content。
    private static int generation;

    private bool subscribed;

    public ClassIslandSettingsPage()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = Message("正在加载 ClassIsland 设置…");
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var token = ++generation;

        if (!subscribed && App.SessionHost is { } session)
        {
            session.StatusChanged += OnSessionStatusChanged;
            subscribed = true;
        }

        TryAttach(0, token);
    }

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        generation++;

        if (subscribed && App.SessionHost is { } session)
        {
            session.StatusChanged -= OnSessionStatusChanged;
            subscribed = false;
        }

        // 只把内容摘下来，不销毁；上游现场还回去。
        if (embeddedContent is { } content && ReferenceEquals(Content, content))
        {
            Content = null;
        }

        RestoreUpstream();
    }

    // 注意必须是实例方法：停机分支要改本页的 Content，静态方法够不到实例状态。
    private void OnSessionStatusChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == 0 || App.SessionHost is not { } session)
            {
                return;
            }

            var status = session.Status;
            if (status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
            {
                // 会话已经停了。只把 embeddedContent 置 null 是不够的：Content 仍然引用着
                // 上一个 DI 容器里的整棵设置界面，而上游 SettingsWindowNew 正是被这些
                // 静态字段钉住的根——一整代窗口 + ViewModel 因此永远回收不掉，
                // 用户点到还会走进已经失效的服务。
                RestoreUpstream();
                if (embeddedContent is { } stale && ReferenceEquals(Content, stale))
                {
                    Content = Message("ClassIsland 会话已停止，重新启动后设置页会自动恢复。");
                }

                embeddedContent = null;
                lastError = null;
                return;
            }

            // 会话恢复后原视觉树属于旧的 DI 容器，不能复用。
            embeddedContent = null;
            if (status == ClassIslandSessionStatus.Running)
            {
                lastError = null;
            }
        });
    }

    private void TryAttach(int attempt, int token)
    {
        if (token != generation)
        {
            return;
        }

        var status = App.SessionHost?.Status ?? ClassIslandSessionStatus.Unknown;
        if (status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
        {
            // 同一份清理放两处：状态事件可能在页面未显示时到达，这里兜住重新进入页面的情况。
            RestoreUpstream();
            embeddedContent = null;
            ShowNotRunning();
            return;
        }

        // 会话正在启动时不要清缓存、也不要报"未运行"，否则用户会看到一闪而过的错误页。
        if (status == ClassIslandSessionStatus.Starting)
        {
            Content = Message("ClassIsland 正在启动…");
        }

        var content = EnsureContent();
        if (content is null)
        {
            if (attempt < MaxAttempts)
            {
                DispatcherTimer.RunOnce(() => TryAttach(attempt + 1, token), RetryInterval);
            }
            else
            {
                Content = Message("ClassIsland 设置暂时不可用。" +
                                  (lastError is null ? string.Empty : Environment.NewLine + lastError));
            }
            return;
        }

        DetachFromPreviousParent(content);
        Content = content;
    }

    private void ShowNotRunning() => Content = Message(
        "ClassIsland 未运行：exusiaisland 插件已禁用，服务会话处于挂起状态。" +
        Environment.NewLine + "在「微信工作台」页启用 ClassIsland 插件后，会话会恢复，本页自动刷新。");

    private static TextBlock Message(string text) => new()
    {
        Text = text,
        Margin = new global::Avalonia.Thickness(28),
        FontSize = 14,
        TextWrapping = TextWrapping.Wrap,
    };

    private static void DetachFromPreviousParent(Control content)
    {
        switch (content.Parent)
        {
            case ContentPresenter presenter when ReferenceEquals(presenter.Content, content):
                presenter.Content = null;
                break;
            case ContentControl owner when ReferenceEquals(owner.Content, content):
                owner.Content = null;
                break;
            case Panel panel:
                panel.Children.Remove(content);
                break;
            case Decorator decorator when ReferenceEquals(decorator.Child, content):
                decorator.Child = null;
                break;
        }
    }

    /// <summary>把 NavigationView 放回上游窗口原来的位置，恢复单例设置窗口的可用性。</summary>
    private static void RestoreUpstream()
    {
        if (upstreamWindow is null || upstreamRoot is null)
        {
            return;
        }

        try
        {
            var host = embeddedContent as Panel;
            var navigationView = host?.Children.OfType<global::FluentAvalonia.UI.Controls.NavigationView>().FirstOrDefault();

            if (host is not null && navigationView is not null)
            {
                host.Children.Remove(navigationView);
                if (upstreamParent is { } parent)
                {
                    var index = Math.Min(upstreamIndex, parent.Children.Count);
                    parent.Children.Insert(index, navigationView);
                }
            }

            upstreamWindow.Content = upstreamRoot;
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to restore the upstream ClassIsland settings window.");
        }
        finally
        {
            upstreamWindow = null;
            upstreamRoot = null;
            upstreamParent = null;
            upstreamIndex = 0;
        }
    }

    private static T? FindByName<T>(Control root, string name) where T : Control
    {
        if (root is T match && root.Name == name)
        {
            return match;
        }

        switch (root)
        {
            case Panel panel:
                foreach (var child in panel.Children.OfType<Control>())
                {
                    var found = FindByName<T>(child, name);
                    if (found is not null)
                    {
                        return found;
                    }
                }
                break;
            case ContentControl contentControl when contentControl.Content is Control inner:
                return FindByName<T>(inner, name);
            case Decorator decorator when decorator.Child is Control child:
                return FindByName<T>(child, name);
        }

        return null;
    }

    private static Control? EnsureContent()
    {
        if (embeddedContent is not null)
        {
            return embeddedContent;
        }

        try
        {
            var window = global::ClassIsland.App.GetService<global::ClassIsland.Views.SettingsWindowNew>();
            if (window?.Content is not Control root)
            {
                lastError = "SettingsWindowNew.Content 为空（" + window?.Content?.GetType().Name + "）。";
                return null;
            }

            // 根视觉第一行是窗口自己的标题栏（红绿灯/拖拽区），嵌入主窗口时要跳过，只搬设置导航本体。
            var navigationView = FindByName<global::FluentAvalonia.UI.Controls.NavigationView>(root, "NavigationView");
            if (navigationView is null)
            {
                lastError = "没有在 SettingsWindowNew 的视觉树里找到 NavigationView。";
                return null;
            }

            upstreamWindow = window;
            upstreamRoot = root;
            upstreamParent = navigationView.Parent as Panel;
            upstreamIndex = upstreamParent?.Children.IndexOf(navigationView) ?? 0;
            upstreamParent?.Children.Remove(navigationView);
            // 窗口内容被搬走的这段时间里，别处打开设置会看到空窗口；给一句可读的说明。
            window.Content = new TextBlock
            {
                Text = "ClassIsland 设置已嵌入 ExusiAI 主窗口的「ClassIsland 设置」页。",
                Margin = new global::Avalonia.Thickness(28),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
            };

            navigationView.DataContext = window.DataContext;
            navigationView.HorizontalAlignment = HorizontalAlignment.Stretch;
            navigationView.VerticalAlignment = VerticalAlignment.Stretch;
            navigationView.OpenPaneLength = 240;
            // 嵌入后可用宽度比原窗口窄，用紧凑图标栏把横向空间让给设置内容；点汉堡仍可展开完整导航。
            navigationView.PaneDisplayMode = global::FluentAvalonia.UI.Controls.NavigationViewPaneDisplayMode.LeftCompact;

            // Frame 里的设置页是动态创建的 UserControl，默认不拉伸会让卡片按自然宽度溢出。
            var navigationFrame = FindByName<global::FluentAvalonia.UI.Controls.Frame>(navigationView, "NavigationFrame");
            if (navigationFrame is not null)
            {
                navigationFrame.HorizontalAlignment = HorizontalAlignment.Stretch;
                navigationFrame.VerticalAlignment = VerticalAlignment.Stretch;
                navigationFrame.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                navigationFrame.VerticalContentAlignment = VerticalAlignment.Stretch;
                // 每次重建内容只挂一次，避免 Navigated 重复叠加。
                if (navigationFrame.Tag is not "exusi-navigated")
                {
                    navigationFrame.Tag = "exusi-navigated";
                    navigationFrame.Navigated += (_, args) =>
                    {
                        if (args.Content is Control page)
                        {
                            page.HorizontalAlignment = HorizontalAlignment.Stretch;
                            page.VerticalAlignment = VerticalAlignment.Stretch;
                        }
                    };
                }
            }

            // 默认停在 ClassIsland 自己定义的启动设置页（一般为「基本」），否则右侧内容区是空的。
            var startupPage = global::ClassIsland.Core.Services.Registry.SettingsWindowRegistryService.Registered
                .FirstOrDefault(x => x.Id == global::ClassIsland.Views.SettingsWindowNew.StartupSettingsPage);
            if (startupPage is not null)
            {
                // 丢弃 Task 会把异常留成未观察任务；显式观察并记日志。
                _ = NavigateSafelyAsync();

                async System.Threading.Tasks.Task NavigateSafelyAsync()
                {
                    try
                    {
                        await window.NavigateTo(startupPage);
                    }
                    catch (Exception exception)
                    {
                        lastError = exception.GetType().Name + ": " + exception.Message;
                        App.Logger?.LogWarning(exception, "Failed to navigate the embedded ClassIsland settings.");
                    }
                }
            }

            // NavigationView 单独挂在 UserControl 里不会自动撑满，用一层 Grid 兜底拉伸。
            var host = new Grid();
            host.Children.Add(navigationView);
            embeddedContent = host;
            lastError = null;
            return host;
        }
        catch (Exception exception)
        {
            lastError = exception.GetType().Name + ": " + exception.Message;
            return null;
        }
    }

}
