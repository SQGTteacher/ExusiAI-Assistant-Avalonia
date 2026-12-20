using Avalonia.Threading;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard;

/// <summary>
/// 插件运行期的共享状态：设置、当前日期、当天数据与写盘防抖。
/// 所有 UI 页面只通过本类读写数据，保证编辑页、设置页与全屏窗口始终看到同一份内容。
/// </summary>
public sealed class HomeworkBoardSession : IDisposable
{
    private readonly HomeworkStore store;
    private readonly IExtensionLogger logger;
    private static readonly TimeSpan SaveDebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly object gate = new();
    private CancellationTokenSource? debounce;
    // 写在锁内、读在锁外（UI 通知回调里要用它），用 volatile 保证跨线程可见。
    private volatile bool disposed;

    public HomeworkBoardSession(HomeworkStore store, IExtensionLogger logger)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public HomeworkStore Store => store;

    /// <summary>页面与窗口管理器共用同一份日志，后台线程的异常统一写到这里。</summary>
    internal IExtensionLogger Logger => logger;

    public BoardSettings Settings { get; private set; } = new();

    public DateOnly CurrentDate { get; private set; } = DateOnly.FromDateTime(DateTime.Today);

    public HomeworkDay Day { get; private set; } = new();

    public string? LastError { get; private set; }

    public DateTimeOffset? LastSavedAt { get; private set; }

    /// <summary>数据或日期变化，UI 需要整体刷新。</summary>
    public event EventHandler? Changed;

    /// <summary>保存状态变化（成功/失败）。</summary>
    public event EventHandler? SaveStateChanged;

    public void Load()
    {
        Settings = store.LoadSettings();
        var start = DateOnly.FromDateTime(DateTime.Today);
        if (Settings.RememberLastDate && HomeworkDay.Parse(Settings.LastDate) is { } remembered)
        {
            start = remembered;
        }

        CurrentDate = start;
        Day = store.LoadDay(start, Settings);
        RaiseChanged();
    }

    public void GoToDay(DateOnly date)
    {
        Save();
        CurrentDate = date;
        Day = store.LoadDay(date, Settings);
        // 必须与后台 SaveCore 走同一把门闩：旧实现在锁外写 settings.json，
        // 会和防抖保存同时抢同一个临时文件，导致刚改的模板/科目静默丢失。
        lock (gate)
        {
            if (Settings.RememberLastDate)
            {
                Settings.LastDate = HomeworkDay.Format(date);
                if (!store.TrySaveSettings(Settings, out var settingsError))
                {
                    LastError = settingsError;
                    logger.Warning("作业设置保存失败：" + settingsError);
                }
            }
        }

        RaiseChanged();
    }

    public void MoveDays(int delta) => GoToDay(CurrentDate.AddDays(delta));

    public void GoToToday() => GoToDay(DateOnly.FromDateTime(DateTime.Today));

    public void SetTemplate(string template)
    {
        var normalized = LayoutTemplates.Normalize(template);
        UpdateSettings(settings => settings.Template = normalized);
        Day.Template = normalized;
    }

    public bool ToggleSubject(string subjectId)
    {
        if (!SubjectCatalog.IsKnown(Settings, subjectId))
        {
            return false;
        }

        var list = Settings.EnabledSubjects.ToList();
        if (list.Exists(id => string.Equals(id, subjectId, StringComparison.Ordinal)))
        {
            list.RemoveAll(id => string.Equals(id, subjectId, StringComparison.Ordinal));
        }
        else
        {
            if (list.Count >= SubjectCatalog.VisibleCount)
            {
                LastError = "最多只能启用 " + SubjectCatalog.VisibleCount + " 门科目，请先取消一门。";
                RaiseSaveState();
                return false;
            }

            list.Add(subjectId);
        }

        UpdateSettings(settings => settings.EnabledSubjects = list);
        return true;
    }

    /// <summary>改内置/自定义科目的显示名；内置留空恢复默认。失败原因写入 LastError 供设置页显示。</summary>
    public bool RenameSubject(string subjectId, string name) =>
        ApplySubjectChange(() => SubjectCatalog.TryRenameSubject(Settings, subjectId, name, out var error) ? null : error);

    /// <summary>新增自定义科目（不自动启用，用户到「启用科目」里勾选才显示）。</summary>
    public bool AddCustomSubject(string name) =>
        ApplySubjectChange(() => SubjectCatalog.TryAddCustomSubject(Settings, name, out _, out var error) ? null : error);

    /// <summary>删除自定义科目并从启用列表移除；历史作业条目保留不动，内置科目不能删除。</summary>
    public bool RemoveCustomSubject(string subjectId) =>
        ApplySubjectChange(() => SubjectCatalog.TryRemoveCustomSubject(Settings, subjectId, out var error) ? null : error);

    /// <summary>
    /// 科目修改的校验 + 写设置 + 归一必须在同一把 gate 里完成：后台防抖的 SaveCore 会调
    /// TrySaveSettings → Settings.Normalize() 整表替换 SubjectNames/CustomSubjects；
    /// 若与 UI 线程的修改交错，刚改的名字或刚加的科目会被旧副本覆盖而丢失。
    /// </summary>
    private bool ApplySubjectChange(Func<string?> change)
    {
        string? error;
        lock (gate)
        {
            error = change();
            if (error is null)
            {
                LastError = null;
                NormalizeAfterMutationLocked();
            }
            else
            {
                LastError = error;
            }
        }

        if (error is not null)
        {
            RaiseSaveState();
            return false;
        }

        RaiseChanged();
        return true;
    }

    public void UpdateSettings(Action<BoardSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (gate)
        {
            mutate(Settings);
            NormalizeAfterMutationLocked();
        }

        RaiseChanged();
    }

    /// <summary>调用方必须持有 gate：归一设置、整理当天条目并安排防抖保存。</summary>
    private void NormalizeAfterMutationLocked()
    {
        Settings.Normalize();
        Day.EnsureEntries(Settings.VisibleSubjects);
        SaveDebounced();
    }

    /// <summary>立即写盘（切换日期、退出全屏、插件停止时调用）。</summary>
    public void Save()
    {
        try
        {
            SaveCore();
        }
        catch (Exception ex)
        {
            // 磁盘异常不能在后台保存任务里冒泡，否则会变成终结器线程重抛的未观察异常。
            LastError = ex.Message;
            logger.Error("作业数据保存异常：" + ex.Message, ex);
        }

        RaiseSaveState();
    }

    /// <summary>只做磁盘 I/O，不碰任何 UI 通知，因此可以在后台线程直接调用。</summary>
    private void SaveCore()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            // 保存过程中的异常不能被外层吞成 warning：防抖路径上如果只记日志，
            // 界面会继续显示上一轮的"已保存 HH:mm:ss"，用户以为存了，其实一笔都没落盘。
            try
            {
                if (store.TrySaveDay(Day, out var dayError))
                {
                    LastError = null;
                    LastSavedAt = DateTimeOffset.Now;
                }
                else
                {
                    LastError = dayError;
                    logger.Warning("作业数据保存失败：" + dayError);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                logger.Error("作业数据保存异常：" + ex.Message, ex);
            }

            if (Settings.RememberLastDate)
            {
                Settings.LastDate = HomeworkDay.Format(CurrentDate);
            }

            if (!store.TrySaveSettings(Settings, out var settingsError))
            {
                LastError ??= settingsError;
                logger.Warning("作业设置保存失败：" + settingsError);
            }
        }
    }

    /// <summary>数据变化通知，订阅者会整体重建页面控件。</summary>
    private void RaiseChanged() => RaiseOnUiThread(Changed);

    /// <summary>
    /// 保存状态通知是给 UI 页面用的，必须在 UI 线程触发，
    /// 否则订阅者更新控件会抛 "Call from invalid thread"。
    /// </summary>
    private void RaiseSaveState() => RaiseOnUiThread(SaveStateChanged);

    /// <summary>
    /// 已经在 UI 线程上时就同步触发（避免无条件 Post 造成的标签闪烁与延迟），
    /// 在后台线程上时 Post 回 UI 线程；两种情况都保证订阅者的异常不会外溢到保存任务里。
    /// </summary>
    private void RaiseOnUiThread(EventHandler? handler)
    {
        if (handler is null || disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            InvokeHandlers(handler);
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                // 排队期间插件可能已经停用，页面也早已解订阅。
                if (disposed)
                {
                    return;
                }

                InvokeHandlers(handler);
            });
        }
        catch (Exception ex)
        {
            // 宿主退出时调度器已关闭，Post 会抛异常；不能让它冒泡成未观察异常。
            logger.Warning("界面通知投递失败：" + ex.Message);
        }
    }

    /// <summary>逐个订阅者隔离：一个页面出错不耽误其它页面，也不会变成未观察异常。</summary>
    private void InvokeHandlers(EventHandler handler)
    {
        foreach (var target in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler)target)(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                logger.Warning("界面通知处理异常：" + ex.Message);
            }
        }
    }

    /// <summary>内容变化后 500ms 合并写盘，避免每次按键都落文件。</summary>
    public void SaveDebounced()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource current;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            previous = debounce;
            current = new CancellationTokenSource();
            debounce = current;
        }

        CancelQuietly(previous);
        // fire-and-forget：DebouncedSaveAsync 内部整体 try/catch/finally，
        // 不会留下未观察异常（历史崩溃就是这里漏出去的）。
        _ = DebouncedSaveAsync(current);
    }

    /// <summary>
    /// 只取消、不释放：令牌源的释放交给各自的等待任务在 finally 里做，
    /// 否则 Task.Delay 还在等这个令牌时会撞上 ObjectDisposedException。
    /// </summary>
    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 旧任务已经结束并释放了令牌源，属于正常竞争。
        }
    }

    private async Task DebouncedSaveAsync(CancellationTokenSource cts)
    {
        try
        {
            // ConfigureAwait(false)：等待结束后继续留在后台线程，写盘不占 UI 线程。
            await Task.Delay(SaveDebounceDelay, cts.Token).ConfigureAwait(false);
            SaveCore();
            // 控件更新由 RaiseSaveState 自己 marshal 回 UI 线程，这里绝不直接碰控件。
            RaiseSaveState();
        }
        catch (OperationCanceledException)
        {
            // 合并写盘：等待期间又有新编辑到达，本次取消属于正常流程。
        }
        catch (Exception ex)
        {
            // fire-and-forget 任务里的异常必须自己吃掉并记录，
            // 否则终结器线程会重抛 AggregateException 直接终止宿主进程。
            logger.Warning("防抖保存异常：" + ex.Message);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(debounce, cts))
                {
                    debounce = null;
                }
            }

            // 本任务独占这个令牌源（取消方只 Cancel 不 Dispose），这里安全释放。
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? pending;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            pending = debounce;
            debounce = null;
        }

        CancelQuietly(pending);

        // 先落盘再标记已释放：SaveCore 在 disposed 时会直接返回，顺序反了就丢最后一笔编辑。
        try
        {
            SaveCore();
        }
        catch (Exception ex)
        {
            logger.Error("退出前保存失败：" + ex.Message, ex);
        }

        lock (gate)
        {
            disposed = true;
        }

        // 不在这里 Dispose(pending)：等待方可能还在 Task.Delay 里用它，由它的 finally 负责释放。
        // 停用期间也不再发 UI 通知，免得已拆掉的页面被回调。
    }
}
