using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 独立的全屏展示窗口：无边框、不进任务栏、不抢主窗口焦点。
/// 单例由 <see cref="HomeworkBoardWindowHost"/> 管理；Esc 或长按右下角按钮退出。
/// </summary>
internal sealed class HomeworkBoardWindow : Window
{
    private readonly HomeworkBoardSession session;
    private readonly BoardView board;
    private bool dateNavigationPending;

    /// <summary>Esc / 长按按钮等窗口内触发的退出：宿主必须据此复位 onScreen、写盘并重新允许再打开。</summary>
    public event EventHandler? ExitRequested;

    public HomeworkBoardWindow(HomeworkBoardSession session)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));

        Title = "每日作业看板";
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 不用 WindowState.FullScreen：全屏状态下系统接管窗口位置，无法把它移出屏幕。
        // 这里用「无边框 + 手动铺满目标屏幕」，视觉等价，但位置完全可控。
        WindowState = WindowState.Normal;
        Background = new SolidColorBrush(Color.Parse("#0F0F14"));
        board = new BoardView(session);
        Content = board;
        Opened += OnOpened;
        // 关闭时立刻断开看板对 session / 定时器的强引用，
        // 不依赖视觉树 detach 是否触发（重复开关窗口时这是主要泄漏源）。
        Closed += OnClosed;
        this.session.Changed += OnSessionChanged;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        session.Changed -= OnSessionChanged;
        board.Detach();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        var topmost = session.Settings.AlwaysOnTop;
        if (Topmost != topmost)
        {
            Topmost = topmost;
        }
    }

    /// <summary>请求退出全屏展示，由宿主完成 onScreen 复位与保存。</summary>
    internal void RequestExit() => ExitRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>导出 PNG 时宿主需要拿到正在展示的看板。</summary>
    internal BoardView Board => board;

    /// <summary>把窗口停到屏幕外（远小于 -32000 这个系统最小化哨兵值，避免被当成最小化）。</summary>
    private static readonly PixelPoint ParkedPosition = new(-16000, -16000);

    private void OnOpened(object? sender, EventArgs e)
    {
        Topmost = session.Settings.AlwaysOnTop;
        ApplyTargetScreen(session.Settings.TargetScreenIndex);
        Activate();
    }

    /// <summary>铺满目标屏幕（DIP 尺寸 = 物理尺寸 / 缩放）。</summary>
    internal void ApplyTargetScreen(int index)
    {
        var screens = Screens;
        if (screens is null || screens.All.Count == 0)
        {
            return;
        }

        var target = screens.All[Math.Clamp(index, 0, screens.All.Count - 1)];
        var scaling = target.Scaling <= 0 ? 1.0 : target.Scaling;
        Position = target.Bounds.Position;
        Width = target.Bounds.Width / scaling;
        Height = target.Bounds.Height / scaling;
    }

    /// <summary>进入展示：铺满目标屏幕并转为可见。</summary>
    internal void ShowCompletely(int screenIndex)
    {
        ApplyTargetScreen(screenIndex);
        Topmost = session.Settings.AlwaysOnTop;
        // 窗口停到屏幕外期间不会触发隐藏事件；重新展示时强制重建看板，
        // 保证编辑过的作业内容与格式立即反映出来。
        board.RefreshContent();
        Activate();
    }

    /// <summary>
    /// 退出展示：把窗口挪到屏幕外。
    /// 不用 Hide：Windows 上反复 Hide/Show 全屏窗口会重建渲染表面（实测约 8MB/次）。
    /// </summary>
    internal void HideCompletely() => Position = ParkedPosition;

    /// <summary>键盘/触控只发起一次异步导航；快速重复按键由会话切换冻结自然忽略，不阻塞 UI 线程。</summary>
    private async Task NavigateDateAsync(Func<Task<bool>> navigate)
    {
        if (dateNavigationPending) return;
        dateNavigationPending = true;
        try { await navigate().ConfigureAwait(true); }
        catch (Exception ex) { session.Logger.Warning("看板切换日期失败：" + ex.Message); }
        finally { dateNavigationPending = false; }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                RequestExit();
                return;
            case Key.Left:
                e.Handled = true;
                if (board.PageCount > 1)
                {
                    board.TryMovePage(-1);
                }
                else
                {
                    _ = NavigateDateAsync(() => session.MoveDaysAsync(-1));
                }
                return;
            case Key.Right:
                e.Handled = true;
                if (board.PageCount > 1)
                {
                    board.TryMovePage(1);
                }
                else
                {
                    _ = NavigateDateAsync(() => session.MoveDaysAsync(1));
                }
                return;
            case Key.PageUp:
                e.Handled = true;
                _ = NavigateDateAsync(() => session.MoveDaysAsync(-1));
                return;
            case Key.PageDown:
                e.Handled = true;
                _ = NavigateDateAsync(() => session.MoveDaysAsync(1));
                return;
            case Key.T:
                e.Handled = true;
                _ = NavigateDateAsync(() => session.GoToTodayAsync());
                return;
        }

        base.OnKeyDown(e);
    }
}
