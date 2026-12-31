using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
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
    private readonly object exportGate = new();
    private BoardExportLease? activeLease;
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
        _ = SaveAfterCloseAsync();
    }

    private async Task SaveAfterCloseAsync()
    {
        try { await session.SaveAsync().ConfigureAwait(true); }
        catch (Exception ex) { session.Logger.Warning("看板退出保存失败：" + ex.Message); }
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
        _ = RolloverAsync();
    }

    private async Task RolloverAsync()
    {
        try { await session.GoToTodayAsync().ConfigureAwait(true); }
        catch (Exception ex) { session.Logger.Warning("看板跨天自动轮换失败：" + ex.Message); }
    }

    /// <summary>
    /// 把当前日期的全部看板页原子发布为独立 PNG 批次。固定会话快照，不改变 onScreen、不抢焦点。
    /// 必须从 UI 线程调用；同会话互斥由导出租约保证。
    /// </summary>
    public Task<BoardExportResult> ExportImageAsync(CancellationToken cancellationToken = default)
    {
        EnsureCanExport();
        var lease = BeginExport(cancellationToken, out var refusal);
        if (lease is null)
        {
            return Task.FromResult(Refused(refusal));
        }

        try
        {
            var target = ResolveExportTarget(lease.Snapshot.TargetScreenIndex);
            return ExportWithLeaseAsync(lease, target.Size, target.Scale);
        }
        catch
        {
            ReleaseHostLease(lease);
            throw;
        }
    }

    /// <summary>测试/宿主可指定目标 DIP 尺寸与倍率；不读屏幕也不显示窗口。</summary>
    internal Task<BoardExportResult> ExportImageAsync(Size size, double scale, CancellationToken cancellationToken = default)
    {
        EnsureCanExport();
        var lease = BeginExport(cancellationToken, out var refusal);
        if (lease is null)
        {
            return Task.FromResult(Refused(refusal));
        }

        return ExportWithLeaseAsync(lease, size, scale);
    }

    internal BoardExportLimits ExportLimits { get; set; } = new();

    internal BoardExportHooks? ExportHooks { get; set; }

    private void EnsureCanExport()
    {
        if (disposed)
        {
            throw new InvalidOperationException("作业看板已停用。");
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException("导出图片必须在 UI 线程调用。");
        }
    }

    private BoardExportLease? BeginExport(CancellationToken cancellationToken, out string? refusal)
    {
        var lease = session.TryBeginExport(cancellationToken, out refusal);
        if (lease is null)
        {
            return null;
        }

        lock (exportGate)
        {
            if (disposed)
            {
                lease.Dispose();
                refusal = "作业看板已停用。";
                return null;
            }

            activeLease = lease;
        }

        return lease;
    }

    private static BoardExportResult Refused(string? refusal) =>
        new(0, [], [refusal ?? "导出未开始。"], false)
        {
            Outcome = refusal == "已有导出正在进行，请等待完成或先取消。" ? BoardExportOutcome.Busy : BoardExportOutcome.Failed,
        };

    private void ReleaseHostLease(BoardExportLease lease)
    {
        lock (exportGate)
        {
            if (ReferenceEquals(activeLease, lease))
            {
                activeLease = null;
            }
        }

        lease.Dispose();
    }

    private async Task<BoardExportResult> ExportWithLeaseAsync(BoardExportLease lease, Size size, double scale)
    {
        var snapshot = lease.Snapshot;
        var token = lease.Token;
        var limits = ExportLimits ?? new BoardExportLimits();
        var hooks = ExportHooks;
        var files = new List<string>();
        var errors = new List<string>();
        var pageCount = 0;
        var cancelled = false;
        BoardView? board = null;
        BoardExportBatch? batch = null;
        var outcome = BoardExportOutcome.Failed;
        string? batchDirectory = null;
        try
        {
            if (!double.IsFinite(scale) || scale <= 0)
            {
                scale = 1.0;
            }

            if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            {
                errors.Add("导出目标尺寸无效，无法完整排版。");
                outcome = BoardExportOutcome.LayoutIncomplete;
                return new BoardExportResult(0, files, errors, false) { Outcome = outcome };
            }

            var exactWidth = size.Width * scale;
            var exactHeight = size.Height * scale;
            if (!double.IsFinite(exactWidth) || !double.IsFinite(exactHeight) || exactWidth < 1 || exactHeight < 1
                || exactWidth > int.MaxValue || exactHeight > int.MaxValue)
            {
                errors.Add("导出目标像素尺寸超出可表示范围。");
                outcome = BoardExportOutcome.LayoutIncomplete;
                return new BoardExportResult(0, files, errors, false) { Outcome = outcome };
            }

            var width = (int)Math.Round(exactWidth);
            var height = (int)Math.Round(exactHeight);
            var pixelCount = (long)width * height;
            var bitmapBytes = pixelCount * 4;
            if (width > limits.MaxDimension || height > limits.MaxDimension || pixelCount > limits.MaxPixelCount
                || bitmapBytes > limits.MaxBitmapBytes)
            {
                errors.Add("导出尺寸 " + width.ToString(CultureInfo.InvariantCulture) + "×" + height.ToString(CultureInfo.InvariantCulture)
                    + " 超过像素或位图内存预算。");
                outcome = BoardExportOutcome.LayoutIncomplete;
                return new BoardExportResult(0, files, errors, false) { Outcome = outcome };
            }

            board = new BoardView(snapshot);
            board.SetExportMode(true);
            var plan = board.PrepareForExport(size);
            pageCount = plan.PageCount;
            if (!plan.IsComplete)
            {
                errors.Add(plan.IncompleteReason ?? "看板未能完整排版。");
                outcome = BoardExportOutcome.LayoutIncomplete;
                return new BoardExportResult(pageCount, files, errors, false) { Outcome = outcome };
            }

            if (pageCount == 0)
            {
                errors.Add("没有可导出的页面。");
                outcome = BoardExportOutcome.Failed;
                return new BoardExportResult(0, files, errors, false) { Outcome = outcome };
            }

            if (pageCount > limits.MaxPages)
            {
                errors.Add("页数超过导出预算（" + limits.MaxPages.ToString(CultureInfo.InvariantCulture) + " 页）。");
                outcome = BoardExportOutcome.LayoutIncomplete;
                return new BoardExportResult(pageCount, files, errors, false) { Outcome = outcome };
            }

            token.ThrowIfCancellationRequested();
            batch = BoardExportBatch.Create(session.Store.Root, snapshot.Date, hooks);
            for (var index = 0; index < pageCount; index++)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (hooks?.BeforePage is not null)
                    {
                        await hooks.BeforePage(index, token);
                    }

                    token.ThrowIfCancellationRequested();
                    board.ShowExportPage(index);
                    board.Measure(size);
                    board.Arrange(new Rect(size));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                    if (hooks?.AfterYield is not null)
                    {
                        await hooks.AfterYield(index, token);
                    }

                    token.ThrowIfCancellationRequested();
                    board.Measure(size);
                    board.Arrange(new Rect(size));

                    var path = batch.PagePath(index, pageCount);
                    using (var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96 * scale, 96 * scale)))
                    {
                        bitmap.Render(board);
                        bitmap.Save(path);
                    }

                    FlushFile(path);
                    hooks?.AfterSave?.Invoke(index, path);
                    batch.VerifyPage(path, width, height);
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add("第 " + (index + 1).ToString(CultureInfo.InvariantCulture) + " 页：" + ex.Message);
                    break;
                }
            }

            if (errors.Count == 0)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    files.AddRange(batch.Publish(pageCount));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add("发布导出批次：" + ex.Message);
                }
            }

            if (errors.Count == 0)
            {
                outcome = BoardExportOutcome.Completed;
                batchDirectory = batch.FinalDirectory;
                foreach (var file in files)
                {
                    session.Logger.Information("作业看板导出图片：" + file + " " + width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            outcome = BoardExportOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            outcome = BoardExportOutcome.Failed;
        }
        finally
        {
            board?.Detach();
            batch?.Dispose();
            ReleaseHostLease(lease);
        }

        return new BoardExportResult(pageCount, files, errors, cancelled)
        {
            Outcome = outcome,
            BatchDirectory = batchDirectory,
        };
    }

    private static void FlushFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>单页沿用旧名；多页按自然顺序编号，避免静默只导出第一页。</summary>
    internal static string ExportPagePath(string basePath, int pageIndex, int pageCount)
    {
        if (pageCount <= 1)
        {
            return basePath;
        }

        var directory = Path.GetDirectoryName(basePath);
        var stem = Path.GetFileNameWithoutExtension(basePath);
        var digits = Math.Max(2, pageCount.ToString(CultureInfo.InvariantCulture).Length);
        var name = stem + "-" + (pageIndex + 1).ToString("D" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + ".png";
        return string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name);
    }

    /// <summary>用目标屏的真实 DIP 尺寸确定导出排版；不 Show 窗口。</summary>
    private (Size Size, double Scale) ResolveExportTarget(int targetScreenIndex)
    {
        var screens = window?.Screens;
        if ((screens is null || screens.All.Count == 0)
            && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            screens = desktop.MainWindow?.Screens;
        }

        if (screens is not null && screens.All.Count > 0)
        {
            var target = screens.All[Math.Clamp(targetScreenIndex, 0, screens.All.Count - 1)];
            var scaling = target.Scaling > 0 ? target.Scaling : 1.0;
            return (new Size(target.Bounds.Width / scaling, target.Bounds.Height / scaling), scaling);
        }

        if (window is not null && window.Bounds.Width >= 200 && window.Bounds.Height >= 200)
        {
            var scaling = window.RenderScaling > 0 ? window.RenderScaling : 1.0;
            return (window.Bounds.Size, scaling);
        }

        return (new Size(1920, 1080), 1.0);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        BoardExportLease? exporting;
        lock (exportGate)
        {
            disposed = true;
            exporting = activeLease;
        }

        exporting?.Cancel();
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
