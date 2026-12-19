using Avalonia;
using Avalonia.Threading;
using Avalonia.Media.Imaging;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 全屏窗口的单例管理：重复点击「全屏展示」只激活已有窗口，不再新建。
/// 插件停用、宿主退出时统一由 <see cref="Dispose"/> 关闭，避免残留窗口。
/// </summary>
internal sealed class HomeworkBoardWindowHost : IDisposable
{
    private readonly HomeworkBoardSession session;
    private HomeworkBoardWindow? window;
    private bool shown;

    /// <summary>
    /// 看板当前是否真的在屏幕上。不能拿 window != null 代替：退出展示只是把窗口挪到
    /// 屏幕外，窗口对象仍然存在，用它判断会让托盘"隐藏后永远打不开"。
    /// </summary>
    private bool onScreen;
    private bool disposed;
    private DispatcherTimer? rolloverTimer;
    private DateOnly lastSeenToday = DateOnly.FromDateTime(DateTime.Today);

    public HomeworkBoardWindowHost(HomeworkBoardSession session)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        if (Dispatcher.UIThread.CheckAccess())
        {
            StartRolloverTimer();
        }
        else
        {
            PostToUiThread(StartRolloverTimer);
        }
    }

    public bool IsOpen => window is not null;

    /// <summary>
    /// 托盘命令与插件停用都可能从后台线程调进来，而窗口/看板全是 Avalonia 对象，
    /// 因此所有公开入口先判断线程：不在 UI 线程就投递过去。
    /// </summary>
    public void Toggle()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            PostToUiThread(Toggle);
            return;
        }

        if (onScreen)
        {
            CloseOnUiThread();
            return;
        }

        ShowOnUiThread();
    }

    public void Show()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            PostToUiThread(Show);
            return;
        }

        ShowOnUiThread();
    }

    private void ShowOnUiThread()
    {
        if (disposed)
        {
            return;
        }

        if (window is null)
        {
            var created = new HomeworkBoardWindow(session);
            created.ExitRequested += (_, _) => CloseOnUiThread();
            created.Closed += (_, _) =>
            {
                if (ReferenceEquals(window, created))
                {
                    window = null;
                    // 用户用 Alt+F4 之类直接关窗时必须复位：否则下次 Toggle 会新建窗口，
                    // 但 shown 仍为 true 导致永不 Show()，表现为"全屏看板再也打不开"。
                    shown = false;
                    onScreen = false;
                }
            };

            window = created;
        }

        if (!shown)
        {
            // 只在这里真正 Show 一次，之后切换靠位置，避免重建渲染表面。
            window.Show();
            shown = true;
        }
        else if (!window.IsVisible)
        {
            // 窗口被系统隐藏过（Win+D、显示器拓扑变化）：必须重新 Show 才能回来，
            // 只改位置不会让它重新可见。
            window.Show();
        }

        onScreen = true;
        window.ShowCompletely(session.Settings.TargetScreenIndex);
    }

    /// <summary>
    /// 退出展示：窗口只创建一次，退出时挪到屏幕外。
    /// 反复创建销毁、或反复 Hide/Show，都会让进程私有内存线性增长约 8-10MB/次
    /// （Avalonia/Skia 渲染表面反复重建不释放；同一次测试里托管堆仅涨 1.7MB）。
    /// </summary>
    public void Close()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            // 写盘与线程无关：先在当前后台线程落盘，只有窗口操作需要投递到 UI 线程。
            session.Save();
            PostToUiThread(HideWindow);
            return;
        }

        CloseOnUiThread();
    }

    private void CloseOnUiThread()
    {
        HideWindow();
        session.Save();
    }

    private void HideWindow()
    {
        onScreen = false;
        window?.HideCompletely();
    }

    private void StartRolloverTimer()
    {
        if (disposed || rolloverTimer is not null)
        {
            return;
        }

        rolloverTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        rolloverTimer.Tick += OnRolloverTick;
        rolloverTimer.Start();
    }

    /// <summary>跨天自动轮换：与 DailyHomework 一致，日期变化后直接回到今天。</summary>
    private void OnRolloverTick(object? sender, EventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (today == lastSeenToday)
        {
            return;
        }

        lastSeenToday = today;
        session.Logger.Information("作业看板跨天自动轮换到 " + HomeworkDay.Format(today));
        session.GoToToday();
    }

    /// <summary>
    /// 把当前日期的看板渲染成 PNG 并返回文件路径。未在展示时临时进入展示，
    /// 渲染完恢复原状态（隐藏），与 DailyHomework 的导出行为一致。
    /// 必须从 UI 线程调用。
    /// </summary>
    public async Task<string> ExportImageAsync()
    {
        if (disposed)
        {
            throw new InvalidOperationException("作业看板已停用。");
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException("导出图片必须在 UI 线程调用。");
        }

        var wasOnScreen = onScreen;
        ShowOnUiThread();
        try
        {
            var target = window ?? throw new InvalidOperationException("看板窗口尚未创建。");
            var board = target.Board;
            // 等过渲染优先级：Show 之后尺寸变化与 BoardView 的 Rebuild 都要先跑完才能测量。
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                if (board.Bounds.Width >= 200 && board.Bounds.Height >= 200)
                {
                    break;
                }
            }

            var scale = target.RenderScaling;
            if (!double.IsFinite(scale) || scale <= 0)
            {
                scale = 1.0;
            }

            var width = (int)Math.Round(board.Bounds.Width * scale);
            var height = (int)Math.Round(board.Bounds.Height * scale);
            if (width < 1 || height < 1)
            {
                throw new InvalidOperationException("看板尚未完成布局，无法导出。");
            }

            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96 * scale, 96 * scale));
            bitmap.Render(board);
            var path = session.Store.ExportPath(session.CurrentDate);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            bitmap.Save(path);
            session.Logger.Information("作业看板导出图片：" + path + " " + width + "x" + height);
            return path;
        }
        finally
        {
            if (!wasOnScreen)
            {
                Close();
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        var timer = rolloverTimer;
        rolloverTimer = null;
        if (timer is not null)
        {
            timer.Stop();
            timer.Tick -= OnRolloverTick;
        }

        var existing = window;
        window = null;
        shown = false;
        onScreen = false;
        if (existing is null)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseWindowQuietly(existing);
            return;
        }

        // 插件停用发生在后台线程时，窗口只能在 UI 线程关闭；不阻塞等待。
        PostToUiThread(() => CloseWindowQuietly(existing));
    }

    private void CloseWindowQuietly(HomeworkBoardWindow target)
    {
        try
        {
            target.Close();
        }
        catch (Exception ex)
        {
            session.Logger.Warning("作业看板窗口关闭失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 后台线程的统一投递入口：调度器已关闭（宿主退出）时 Post 会抛异常，
    /// 投递回调本身也可能失败，两种情况都自己消化并写日志，绝不留下未观察异常。
    /// </summary>
    private void PostToUiThread(Action action)
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    session.Logger.Warning("作业看板窗口操作失败：" + ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            session.Logger.Warning("作业看板窗口操作投递失败：" + ex.Message);
        }
    }
}
