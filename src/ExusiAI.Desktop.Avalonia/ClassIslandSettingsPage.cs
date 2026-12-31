using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Services.Registry;
using ExusiAI.Extension.Avalonia;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 把 ClassIsland 原版设置窗口的内容整块搬进 ExusiAI 主窗口。
/// 不重写任何设置界面：SettingsWindowNew 的根视觉本来就是普通 Grid，直接复用。
/// 注意：主窗口创建时 ClassIsland 的 DI 容器还没构建（服务在会话启动阶段注册），
/// 所以这里要等容器就绪后再取内容。
/// </summary>
internal sealed class ClassIslandSettingsPage : UserControl, IPageActivated, IPageDeactivated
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

    // 标题栏被跳过，但其中的“需要重启”按钮和“更多”菜单（实验性功能、数据迁移、诊断）
    // 是入口而不是装饰；把承载它们的 StackPanel 一起搬进宿主页顶部，离开时再放回去。
    private static Control? titleBarActions;
    private static Panel? titleBarActionsParent;
    private static int titleBarActionsIndex;
    private static int titleBarActionsRow;
    private static int titleBarActionsColumn;

    // 嵌入时改过的 NavigationView 属性，还必须给独立设置窗口恢复回来。
    private static double upstreamNavigationOpenPaneLength;
    private static NavigationViewPaneDisplayMode upstreamNavigationPaneDisplayMode;
    private static int upstreamNavigationRow;
    private static int upstreamNavigationColumn;

    // 每次挂载/卸载递增，用作"世代号"：过期的重试回调直接放弃，
    // 避免用户切走页面后回调仍对着已脱离视觉树的实例写 Content。
    private static int generation;

    private bool subscribed;
    private bool pageActive;

    // r74：授权等待可被离页/隐藏/新代次取消，旧调用方不再挂到迟到的共享验证完成；共享判定本身不取消。
    private static readonly CancelableSettingsWait authorizationWait = new();

    public ClassIslandSettingsPage()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = Message("正在加载 ClassIsland 设置…");
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!subscribed && App.SessionHost is { } session)
        {
            session.StatusChanged += OnSessionStatusChanged;
            subscribed = true;
        }

        pageActive = true;
        lastError = null;
        var token = ++generation;
        TryAttach(0, token);
    }

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        pageActive = false;
        generation++;
        authorizationWait.Cancel();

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

    /// <summary>
    /// 页面常驻宿主视觉树后切换页面只会改 IsVisible，不会重新触发 Attached。
    /// 因此重新进入本页时必须主动把上一次耗尽的重试和会话状态重新归一化。
    /// </summary>
    public void OnActivated()
    {
        pageActive = true;
        if (!subscribed && App.SessionHost is { } session)
        {
            session.StatusChanged += OnSessionStatusChanged;
            subscribed = true;
        }

        if (!subscribed)
        {
            return;
        }

        lastError = null;
        var token = ++generation;
        TryAttach(0, token);
    }

    /// <summary>
    /// 主窗口缓存页普通切走只隐藏、不 Detach。离开即令挂载/重试/等待授权的意图失效，撤下可编辑树并清授权；
    /// 上游窗口和服务不销毁，返回时重新经统一授权入口挂载。隐藏页不会启动验证框或执行迟到导航。
    /// </summary>
    public void OnDeactivated()
    {
        pageActive = false;
        generation++;
        authorizationWait.Cancel();
        if (subscribed && App.SessionHost is { } session)
        {
            session.StatusChanged -= OnSessionStatusChanged;
            subscribed = false;
        }

        try
        {
            var window = upstreamWindow;
            if (window is null)
            {
                try { window = global::ClassIsland.App.GetService<global::ClassIsland.Views.SettingsWindowNew>(); }
                catch (Exception exception) { App.Logger?.LogDebug(exception, "Settings window service unavailable while hiding the settings page."); }
            }
            window?.InvalidateSettingsAuthorization();
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to invalidate ClassIsland settings authorization on page hide.");
        }

        RestoreUpstream();
        Content = Message("请重新进入 ClassIsland 设置；隐藏期间不会保留可编辑内容或授权。");
        lastError = null;
    }

    private void OnSessionStatusChanged()
    {
        Dispatcher.UIThread.Post(HandleSessionStatusChanged);
    }

    // 注意必须是实例方法：停机分支要改本页的 Content，静态方法够不到实例状态。
    private void HandleSessionStatusChanged()
    {
        if (!subscribed || App.SessionHost is not { } session)
        {
            return;
        }

        var status = session.Status;
        if (status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
        {
            authorizationWait.Cancel();
            // 会话已经停了。只把 embeddedContent 置 null 是不够的：Content 仍然引用着
            // 上一个 DI 容器里的整棵设置界面，而上游 SettingsWindowNew 正是被这些
            // 静态字段钉住的根——一整代窗口 + ViewModel 因此永远回收不掉，
            // 用户点到还会走进已经失效的服务。
            RestoreUpstream();
            Content = Message("ClassIsland 会话已停止，重新启动后设置页会自动恢复。");
            lastError = null;
            return;
        }

        // 会话恢复后原视觉树属于旧的 DI 容器，不能复用。RestoreUpstream 已在挂起时
        // 清掉 embeddedContent，这里只要重新走一遍挂载即可。关键修复：不能只清缓冲，
        // 页面常驻宿主后并不会再次触发 Attached，必须主动 TryAttach。
        if (status == ClassIslandSessionStatus.Starting && embeddedContent is null)
        {
            Content = Message("ClassIsland 正在启动…");
        }

        lastError = null;
        var token = ++generation;
        TryAttach(0, token);
    }

    private async void TryAttach(int attempt, int token)
    {
        if (token != generation)
        {
            return;
        }

        var waitToken = authorizationWait.Begin();
        try
        {
            var status = App.SessionHost?.Status ?? ClassIslandSessionStatus.Unknown;
            if (status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
            {
                // 同一份清理放两处：状态事件可能在页面未显示时到达，这里兜住重新进入页面的情况。
                RestoreUpstream();
                ShowNotRunning();
                return;
            }

            // 会话正在启动时不要清缓存、也不要报"未运行"，否则用户会看到一闪而过的错误页。
            if (status == ClassIslandSessionStatus.Starting && embeddedContent is null)
            {
                Content = Message("ClassIsland 正在启动…");
            }

            // 直接挂载是独立于上游 Open() 的入口，必须同样先等待管理策略与凭据授权通过。
            var window = global::ClassIsland.App.GetService<global::ClassIsland.Views.SettingsWindowNew>();
            if (window is not null)
            {
                window.EmbeddedHostTopLevel = TopLevel.GetTopLevel(this) ??
                    (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                if (!await window.EnsureSettingsAuthorizedAsync(waitToken))
                {
                    if (token == generation && !waitToken.IsCancellationRequested)
                    {
                        ShowAuthorizationRequired();
                    }
                    return;
                }
            }
            if (waitToken.IsCancellationRequested || token != generation || App.SessionHost?.Status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
            {
                return;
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

            if (!ReferenceEquals(Content, content))
            {
                DetachFromPreviousParent(content);
                Content = content;
            }
        }
        catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
        {
            // 离页/隐藏/会话停止或新代次取代了这次授权等待：这只是旧意图被取消，不是挂载故障。
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to authorize or attach the embedded ClassIsland settings.");
            if (token == generation)
            {
                RestoreUpstream();
                Content = Message("ClassIsland 设置暂时不可用。");
            }
        }
        finally
        {
            authorizationWait.Release(waitToken);
        }
    }

    private void ShowAuthorizationRequired()
    {
        var retry = new Button
        {
            Content = "重新验证",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(20, 10),
        };
        retry.Click += (_, _) =>
        {
            lastError = null;
            TryAttach(0, ++generation);
        };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "需要验证后才能查看或编辑 ClassIsland 设置",
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "当前管理策略要求验证，或管理凭据已更新。旧页面内容不会在验证前显示。",
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 760,
        });
        panel.Children.Add(retry);
        Content = new Border
        {
            Margin = new Thickness(32),
            Padding = new Thickness(28),
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = panel,
        };
    }

    private void ShowNotRunning()
    {
        var title = new TextBlock
        {
            Text = "ClassIsland 暂时不可用",
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };

        var explanation = new TextBlock
        {
            Text = "ClassIsland 插件已停用，它的设置服务也随之停止。",
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
        };

        var instructions = new TextBlock
        {
            Text = "请到「插件管理」启用 ClassIsland。启用后这里会自动恢复，不需要重启 ExusiAI。",
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var openPlugins = new Button
        {
            Content = "前往插件管理",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(20, 10),
            Margin = new Thickness(0, 8, 0, 0),
        };
        openPlugins.Click += (_, _) => (TopLevel.GetTopLevel(this) as MainWindow)?.NavigateTo("workspace");

        var details = new StackPanel { Spacing = 12 };
        details.Children.Add(title);
        details.Children.Add(explanation);
        details.Children.Add(instructions);
        details.Children.Add(openPlugins);
        Content = new Border
        {
            Margin = new Thickness(32),
            Padding = new Thickness(28),
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = details,
        };
    }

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
        try
        {
            if (upstreamWindow is { } window && upstreamRoot is { } root)
            {
                var host = embeddedContent as Panel;
                var navigationView = host?.Children.OfType<NavigationView>().FirstOrDefault();

                if (navigationView is not null)
                {
                    // 恢复独立设置窗口的原始布局；导航控件本身要原样还回去。
                    navigationView.OpenPaneLength = upstreamNavigationOpenPaneLength;
                    navigationView.PaneDisplayMode = upstreamNavigationPaneDisplayMode;
                    host?.Children.Remove(navigationView);
                    if (upstreamParent is { } parent)
                    {
                        var index = Math.Min(upstreamIndex, parent.Children.Count);
                        parent.Children.Insert(index, navigationView);
                    }

                    Grid.SetRow(navigationView, upstreamNavigationRow);
                    Grid.SetColumn(navigationView, upstreamNavigationColumn);
                }

                if (titleBarActions is { } actions)
                {
                    if (actions.Parent is Panel currentParent)
                    {
                        currentParent.Children.Remove(actions);
                    }
                    if (titleBarActionsParent is { } originalParent && !originalParent.Children.Contains(actions))
                    {
                        var index = Math.Min(titleBarActionsIndex, originalParent.Children.Count);
                        originalParent.Children.Insert(index, actions);
                    }
                    Grid.SetRow(actions, titleBarActionsRow);
                    Grid.SetColumn(actions, titleBarActionsColumn);
                }

                window.InvalidateSettingsAuthorization();
                window.EmbeddedNavigationHandler = null;
                window.EmbeddedHostTopLevel = null;
                window.Content = root;
            }
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to restore the upstream ClassIsland settings window.");
        }
        finally
        {
            // 关键：静态缓存必须一起清掉，否则 LRU 淘汰页面后再次进入会早返回一个空 Grid。
            embeddedContent = null;
            upstreamWindow = null;
            upstreamRoot = null;
            upstreamParent = null;
            upstreamIndex = 0;
            titleBarActions = null;
            titleBarActionsParent = null;
            titleBarActionsIndex = 0;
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

    private Control? EnsureContent()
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
            var navigationView = FindByName<NavigationView>(root, "NavigationView");
            if (navigationView is null)
            {
                lastError = "没有在 SettingsWindowNew 的视觉树里找到 NavigationView。";
                return null;
            }

            upstreamWindow = window;
            upstreamRoot = root;
            upstreamParent = navigationView.Parent as Panel;
            upstreamIndex = upstreamParent?.Children.IndexOf(navigationView) ?? 0;
            upstreamNavigationOpenPaneLength = navigationView.OpenPaneLength;
            upstreamNavigationPaneDisplayMode = navigationView.PaneDisplayMode;
            upstreamNavigationRow = Grid.GetRow(navigationView);
            upstreamNavigationColumn = Grid.GetColumn(navigationView);
            upstreamParent?.Children.Remove(navigationView);
            // 先在 NameScope 仍完整时抓住标题栏操作区（“更多”菜单与“需要重启”）。
            var titleBarActionsCandidate = window.FindControl<Control>("TitleBarActions");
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
            navigationView.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;

            // 窗口的 CommandBindings 留在原 Window 上，导航树搬走后路由就断了：
            // 宿主根 Grid 建好后会补同样的绑定，抽屉和“需要重启”才能继续工作。

            // 设置页里的“前往组件/外观”等链接经 UriNavigationService 走 SettingsWindowNew.OpenUri。
            // 嵌入期间让窗口把导航交还给宿主页，而不是 Show 一个只剩占位文字的窗口。
            window.EmbeddedNavigationHandler = OpenSettingsFromEmbeddedAsync;
            window.EmbeddedHostTopLevel = TopLevel.GetTopLevel(this) ??
                                               (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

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
            var startupPage = SettingsWindowRegistryService.Registered
                .FirstOrDefault(x => x.Id == global::ClassIsland.Views.SettingsWindowNew.StartupSettingsPage);
            if (startupPage is not null)
            {
                // 丢弃 Task 会把异常留成未观察任务；显式观察并记日志。
                _ = NavigateSafelyAsync();

                async Task NavigateSafelyAsync()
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

            // NavigationView 单独挂在 UserControl 里不会自动撑满，用两层 Grid 兜底拉伸：
            // 第 0 行放从标题栏搬出来的操作入口，第 1 行才是设置导航本体。
            var host = new Grid();
            host.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            host.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            var actions = titleBarActionsCandidate;
            if (actions is not null && actions.Parent is Panel actionsParent)
            {
                // 从窗口继承的 DataContext 在搬家后会断（“需要重启”按钮可见性依赖它）。
                actions.DataContext = window.DataContext;
                titleBarActions = actions;
                titleBarActionsParent = actionsParent;
                titleBarActionsIndex = actionsParent.Children.IndexOf(actions);
                titleBarActionsRow = Grid.GetRow(actions);
                titleBarActionsColumn = Grid.GetColumn(actions);
                actionsParent.Children.Remove(actions);
                Grid.SetRow(actions, 0);
                Grid.SetColumn(actions, 0);
                host.Children.Add(actions);
            }

            Grid.SetRow(navigationView, 1);
            Grid.SetColumn(navigationView, 0);
            host.Children.Add(navigationView);
            InstallCommandBindings(host, window);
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

    private static void InstallCommandBindings(Control host, global::ClassIsland.Views.SettingsWindowNew window)
    {
        var bindings = global::Avalonia.Labs.Input.CommandManager.GetCommandBindings(host);
        bindings.Add(new global::Avalonia.Labs.Input.CommandBinding(
            SettingsPageBase.OpenDrawerCommand,
            (_, args) => window.RequestOpenDrawer(args.Parameter)));
        bindings.Add(new global::Avalonia.Labs.Input.CommandBinding(
            SettingsPageBase.CloseDrawerCommand,
            (_, _) => window.ViewModel.IsDrawerOpen = false));
        bindings.Add(new global::Avalonia.Labs.Input.CommandBinding(
            SettingsPageBase.RequestRestartCommand,
            (_, _) => window.RequestRestart()));
    }

    private async Task OpenSettingsFromEmbeddedAsync(string? key, Uri? uri)
    {
        // 页面已隐藏：上游窗口回调可能迟到，此时既不能切回导航，也不能触发新的验证/子页跳转。
        if (!pageActive) return;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is not MainWindow shell ||
            upstreamWindow is not { } window)
        {
            return;
        }

        // 先切到宿主里的设置页，再把窗口导航请求直接送进同一个 NavigationFrame；
        // 绝不能回到 Open()/Show()——那会展示被替换成占位文字的 SettingsWindowNew。
        shell.NavigateTo("classisland-settings");
        if (key is null)
        {
            return;
        }

        var info = SettingsWindowRegistryService.Registered.FirstOrDefault(x => x.Id == key)
                   ?? window.ViewModel.SelectedPageInfo;
        await window.NavigateTo(info, uri);
    }

}

/// <summary>设置页授权等待的单槽取消生命周期：新代次或离页取消并释放旧等待，旧代次释放时不能动新代次。</summary>
internal sealed class CancelableSettingsWait
{
    private CancellationTokenSource? current;

    public CancellationToken Begin()
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref current, next);
        CancelAndDispose(previous);
        return next.Token;
    }

    public void Cancel() => CancelAndDispose(Interlocked.Exchange(ref current, null));

    public void Release(CancellationToken token)
    {
        var source = Volatile.Read(ref current);
        if (source is null || source.Token != token) return;
        if (ReferenceEquals(Interlocked.CompareExchange(ref current, null, source), source))
            source.Dispose();
    }

    private static void CancelAndDispose(CancellationTokenSource? source)
    {
        if (source is null) return;
        try { source.Cancel(); }
        finally { source.Dispose(); }
    }
}
