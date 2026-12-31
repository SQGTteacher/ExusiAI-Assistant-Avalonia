using Avalonia.Threading;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard;

/// <summary>一次保存所处的阶段（含防抖等待期）。</summary>
public enum HomeworkSavePhase
{
    /// <summary>当前日期没有待写数据，最近也没有保存结果。</summary>
    Idle,

    /// <summary>内容已改，正在等防抖或正在写盘。</summary>
    Pending,

    /// <summary>当前日期刚完整保存成功。</summary>
    Saved,

    /// <summary>最近一次保存失败；可调用 RetrySave() 重试。</summary>
    Failed,
}

/// <summary>
/// 一次保存状态的不可变快照。Version 单调递增，Version 更大的状态才是更新的状态；
/// Date 表示这份状态属于哪一天，旧日期的保存结果不会改写新日期的状态。
/// </summary>
public sealed record HomeworkSaveStatus(
    HomeworkSavePhase Phase,
    DateOnly Date,
    DateTimeOffset? SavedAt,
    string? Error,
    long Version);

/// <summary>
/// 插件运行期的共享状态：设置、当前日期、当天数据与写盘防抖。
/// 所有 UI 页面只通过本类读写数据，保证编辑页、设置页与全屏窗口始终看到同一份内容。
/// </summary>
public sealed class HomeworkBoardSession : IDisposable
{
    private readonly HomeworkStore store;
    private readonly IExtensionLogger logger;
    private readonly TimeSpan saveDebounceDelay;
    private static readonly TimeSpan DefaultSaveDebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly object gate = new();
    private CancellationTokenSource? debounce;
    private BoardExportLease? activeExport;
    private readonly List<Task> scheduledSaves = [];
    private readonly SemaphoreSlim navigationTurn = new(1, 1);
    // 保存任务队列：在 gate 内捕获快照并分配单调序号后入队。已取得“写许可”的快照由单一后台泵按入队顺序执行；
    // 只有仍在测试/诊断钩子中、尚未取得写许可的旧任务可被后来的新快照越过，恢复后按序号识别为过期而不覆盖新版本。
    private readonly LinkedList<SaveJob> saveQueue = new();
    private readonly SemaphoreSlim saveAdmissionSignal = new(0);
    private bool savePumpRunning;
    private long lastStartedSaveSequence;
    private long snapshotSequence;
    private long lastAppliedSequence;
    private long lastSavedAtSequence;
    private Task? activeTransition;
    private long stopPreparationSequence;
    private long activeStopGeneration;
    private bool transitionInProgress;
    private bool stopFrozen;
    private bool stopCommitted;
    private bool stopPersistedChanges;
    private long changeRevision;
    private long durableRevision;
    // 分别标记正文与设置的待保存修订。仅切换设置时不再写空作业正文文件；仅正文变更也不因设置写而误报。
    private long dayDirtyRevision;
    private long settingsDirtyRevision;
    private string durableDaySignature = string.Empty;
    private bool loadedOnce;
    private HomeworkReadStatus dayLoadStatus = HomeworkReadStatus.Missing;
    private string? dayLoadError;
    private HomeworkReadStatus settingsLoadStatus = HomeworkReadStatus.Missing;
    private string? settingsLoadError;

    // 每次 Load / GoToDay 换一代。防抖任务只有在快照所属的代仍是当前代时才允许写盘。
    private long dayEpoch;

    private HomeworkSaveStatus saveStatus = new(
        HomeworkSavePhase.Idle,
        DateOnly.FromDateTime(DateTime.Today),
        null,
        null,
        0);

    // 写在锁内、读在锁外（UI 通知回调里要用它），用 volatile 保证跨线程可见。
    private volatile bool disposed;

    public HomeworkBoardSession(HomeworkStore store, IExtensionLogger logger)
        : this(store, logger, DefaultSaveDebounceDelay)
    {
    }

    /// <summary>测试用：注入更短的防抖时段，避免每个用例都等 500ms。</summary>
    internal HomeworkBoardSession(HomeworkStore store, IExtensionLogger logger, TimeSpan saveDebounceDelay)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (saveDebounceDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(saveDebounceDelay));
        }

        this.saveDebounceDelay = saveDebounceDelay;
    }

    public HomeworkStore Store => store;

    /// <summary>页面与窗口管理器共用同一份日志，后台线程的异常统一写到这里。</summary>
    internal IExtensionLogger Logger => logger;

    public BoardSettings Settings { get; private set; } = new();

    public DateOnly CurrentDate { get; private set; } = DateOnly.FromDateTime(DateTime.Today);

    /// <summary>每次 Load/GoToDay 重建当前内存代次；编辑页据此识别同日的重新载入，不能只看日期/科目。</summary>
    internal long DayGeneration { get { lock (gate) return dayEpoch; } }

    public HomeworkDay Day { get; private set; } = new();

    /// <summary>最近一次错误（保存、读取错误或科目校验错误，旧 UI 仍用它显示提示）。</summary>
    public string? LastError { get; private set; }

    /// <summary>最近一次确认接受外部删除时旧备份的归档去向；无旧备份为 null，普通重载也重置为 null。</summary>
    public string? LastArchivedBackupPath { get; private set; }

    /// <summary>当前日期最近一次读取的分类；损坏/占用/不支持版本都不允许自动覆盖。</summary>
    public HomeworkReadStatus DayLoadStatus { get { lock (gate) return dayLoadStatus; } }

    /// <summary>设置最近一次读取的分类。</summary>
    public HomeworkReadStatus SettingsLoadStatus { get { lock (gate) return settingsLoadStatus; } }

    /// <summary>当前作业正文是否可编辑并尝试保存；只读预览时为 false。</summary>
    public bool IsDayWritable { get { lock (gate) return IsDayWritableLocked(); } }

    /// <summary>设置是否可编辑并尝试保存。</summary>
    public bool IsSettingsWritable { get { lock (gate) return settingsLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing; } }

    /// <summary>当前会话是否可接受编辑；任一读取不可用或停机冻结时均为只读。</summary>
    public bool IsContentWritable { get { lock (gate) return CanMutateLocked(); } }

    private bool IsDayWritableLocked() => dayLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing;

    private bool CanMutateLocked() => !disposed && !stopFrozen && !transitionInProgress && IsDayWritableLocked()
        && settingsLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing;

    private bool CanMutate() { lock (gate) return CanMutateLocked(); }

    /// <summary>当前日期最近一次成功写盘的时间；切换日期后清空，不再沿用上一日期的时间。</summary>
    public DateTimeOffset? LastSavedAt { get; private set; }

    /// <summary>当前保存状态（不可变快照，可跨线程读）。</summary>
    public HomeworkSaveStatus SaveStatus => Volatile.Read(ref saveStatus);

    /// <summary>当前日期是否有待写的改动正在等防抖或写盘。</summary>
    public bool IsSavePending => SaveStatus.Phase == HomeworkSavePhase.Pending;

    /// <summary>数据或日期变化，UI 需要整体刷新。</summary>
    public event EventHandler? Changed;

    /// <summary>保存阶段每次变化（Pending / Saved / Failed / Idle）。处理器请读当前 SaveStatus。</summary>
    public event EventHandler? SaveStatusChanged;

    /// <summary>
    /// 旧的保存终态通知：在所有写入完成后触发（旧看板 Viewer 以它触发重绘），
    /// 校验类错误（未发生写盘）也仍通过它发出以兼容旧页面。
    /// 新的保存标签请使用 <see cref="SaveStatus"/> / <see cref="SaveStatusChanged"/>。
    /// </summary>
    public event EventHandler? SaveStateChanged;

    /// <summary>停机准备冻结/解冻时需要禁用或恢复编辑入口。</summary>
    internal event EventHandler? StopPreparationChanged;

    /// <summary>冻结前同步通知活动编辑页：先把界面已显示但尚未派发 TextChanged 的输入交给会话。</summary>
    internal event EventHandler? StopPreparationStarting;

    /// <summary>导航队列接受请求前通知所有活动编辑页：先交接可见输入并同步冻结，再允许会话捕获快照。</summary>
    internal event EventHandler? NavigationStarting;

    /// <summary>所有活动页都已交接可见输入并冻结后触发；各页据此统一显示同一份已接受快照，不能让先处理的页保留旧缓冲。</summary>
    internal event EventHandler? NavigationInputCommitted;

    /// <summary>一次导航请求结束（无论成功/失败/取消）；配对递减编辑页的临时冻结。</summary>
    internal event EventHandler? NavigationFinished;

    internal bool IsStopFrozen
    {
        get
        {
            lock (gate)
            {
                return stopFrozen;
            }
        }
    }

    /// <summary>载入设置与起始日。已有尚未落盘的本次修改时拒绝重载，避免取消待保存任务后丢数据。</summary>
    public bool Load()
    {
        CancellationTokenSource? pending;
        bool loaded;
        string? loadError = null;
        lock (gate)
        {
            if (disposed) return false;
            if (transitionInProgress)
            {
                LastError = "正在切换日期，请等待完成后再重新载入。";
                return false;
            }
            if (stopFrozen)
            {
                LastError = "正在准备停机保存，不能重新载入。";
                return false;
            }
            if (loadedOnce && (changeRevision != durableRevision || saveStatus.Phase == HomeworkSavePhase.Pending))
            {
                LastError = "当前有尚未落盘的修改，不能重新载入覆盖；请先重试保存。";
                return false;
            }
            pending = debounce;
            debounce = null;
            var settingsResult = store.ReadSettings();
            settingsLoadStatus = settingsResult.Status;
            settingsLoadError = settingsResult.Error;
            if (settingsResult.Value is { } loadedSettings)
            {
                Settings = loadedSettings;
            }
            else
            {
                var placeholder = new BoardSettings();
                placeholder.Normalize();
                Settings = placeholder;
                if (settingsResult.Status != HomeworkReadStatus.Missing) loadError = "设置读取失败：" + settingsResult.Error;
            }

            var start = DateOnly.FromDateTime(DateTime.Today);
            if (settingsResult.IsWritable && Settings.RememberLastDate && HomeworkDay.Parse(Settings.LastDate) is { } remembered)
            {
                start = remembered;
            }

            CurrentDate = start;
            var dayResult = store.ReadDay(start, Settings);
            dayLoadStatus = dayResult.Status;
            dayLoadError = dayResult.Error;
            Day = dayResult.Value ?? HomeworkDay.Create(start, Settings.ClassName, Settings.VisibleSubjects, Settings.Template);
            dayEpoch++;
            loadedOnce = true;
            dayDirtyRevision = 0;
            settingsDirtyRevision = 0;
            durableDaySignature = DayContentSignature(Day);
            durableRevision = changeRevision;
            lastAppliedSequence = 0;
            lastSavedAtSequence = 0;
            LastSavedAt = null;
            if (!dayResult.IsWritable || !settingsResult.IsWritable)
            {
                var explanation = dayResult.IsWritable ? settingsResult.Error : dayResult.Error;
                loadError ??= "数据读取失败，当前仅可只读查看：" + (explanation ?? "文件暂不可用");
                LastError = loadError;
                SetSaveStatusLocked(HomeworkSavePhase.Failed, start, null, loadError);
            }
            else
            {
                LastError = null;
                SetSaveStatusLocked(HomeworkSavePhase.Idle, start, null, null);
            }
            loaded = true;
        }

        CancelQuietly(pending);
        RaiseChanged();
        RaiseOnUiThread(SaveStatusChanged);
        return loaded;
    }

    /// <summary>
    /// 切到指定日期。会把旧日期先在锁内用最新快照写盘；写失败时不切日并保持 Failed，
    /// 避免把尚未落盘的旧日期改动留在内存里被下一次加载覆盖。
    /// </summary>
    /// <returns>成功切换返回 true；旧日期写盘失败或会话已释放返回 false。</returns>
    /// <summary>兼容同步调用。UI 应使用 GoToDayAsync；该方法把磁盘工作交给单写者，不在状态锁内做 I/O。</summary>
    public bool GoToDay(DateOnly date) => GoToDayAsync(date).GetAwaiter().GetResult();

    /// <summary>日期切换请求按到达顺序串行；快速 A→B→A 最终一致停在最后一次请求，不把 I/O 移出锁后允许乱序。</summary>
    public async Task<bool> GoToDayAsync(DateOnly date)
    {
        var notified = !disposed;
        if (notified)
        {
            RaiseNavigationEvent(NavigationStarting);
            RaiseNavigationEvent(NavigationInputCommitted);
        }
        try
        {
            await navigationTurn.WaitAsync().ConfigureAwait(false);
            try { return await GoToDayCoreAsync(date).ConfigureAwait(false); }
            finally { navigationTurn.Release(); }
        }
        finally
        {
            if (notified) RaiseNavigationEvent(NavigationFinished);
        }
    }

    private async Task<bool> GoToDayCoreAsync(DateOnly date)
    {
        CancellationTokenSource? pending;
        SaveSnapshot snapshot;
        Task<SaveOutcome> pendingSave;
        TaskCompletionSource<bool> transitionCompletion;
        lock (gate)
        {
            if (!CanMutateLocked())
            {
                if (!disposed && !stopFrozen) LastError ??= "当前数据不可写，只能只读查看；请先重新载入并确认成功。";
                return false;
            }

            transitionInProgress = true;
            transitionCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            activeTransition = transitionCompletion.Task;
            pending = debounce;
            debounce = null;
            snapshot = CaptureSnapshotLocked();
            pendingSave = EnqueueSaveLocked(snapshot);
        }

        var moved = false;
        void ReleaseTransition(bool movedResult)
        {
            bool released;
            lock (gate)
            {
                released = transitionInProgress;
                transitionInProgress = false;
                if (ReferenceEquals(activeTransition, transitionCompletion.Task)) activeTransition = null;
            }
            transitionCompletion.TrySetResult(movedResult);
            if (released) RaiseOnUiThread(SaveStatusChanged);
        }

        CancelQuietly(pending);
        try
        {
            var outcome = await pendingSave.ConfigureAwait(false);
            lock (gate)
            {
                if (snapshot.Epoch == dayEpoch) ApplySaveOutcomeLocked(snapshot, outcome);
            }
            if (!outcome.DaySaved)
            {
                RaiseOnUiThread(SaveStatusChanged);
                RaiseOnUiThread(SaveStateChanged);
                return false;
            }

            // 只在过渡态下读取目标；I/O 在 gate 外。目标损坏不改变旧日、旧正文、选区代次。
            HomeworkReadResult<HomeworkDay> targetRead;
            try { targetRead = store.ReadDay(date, Settings); }
            catch (Exception ex) { targetRead = new HomeworkReadResult<HomeworkDay>(HomeworkReadStatus.TemporarilyUnavailable, null, ex.Message); }
            if (!targetRead.IsWritable || targetRead.Value is null)
            {
                lock (gate)
                {
                    if (snapshot.Epoch == dayEpoch)
                    {
                        LastError = "无法打开 " + HomeworkDay.Format(date) + "：" + (targetRead.Error ?? "读取失败") + "。原日期与当前内容保持不变。";
                        SetSaveStatusLocked(HomeworkSavePhase.Failed, snapshot.Date, LastSavedAt, LastError);
                    }
                }
                RaiseOnUiThread(SaveStatusChanged);
                RaiseOnUiThread(SaveStateChanged);
                return false;
            }

            var settingsSaved = outcome.SettingsSaved;
            string? settingsError = null;
            BoardSettings? committedSettings = null;
            if (Settings.RememberLastDate)
            {
                // 切日的 LastDate 设置写与正文快照走同一条 FIFO 发布队列，不再绕过单写者直接写盘。
                BoardSettings nextSettings;
                Task<SaveOutcome> settingsWrite;
                lock (gate)
                {
                    nextSettings = CloneSettings(Settings);
                    nextSettings.LastDate = HomeworkDay.Format(date);
                    settingsWrite = EnqueueLastDateSettingsLocked(nextSettings);
                }
                var settingsOutcome = await settingsWrite.ConfigureAwait(false);
                settingsSaved = settingsOutcome.SettingsSaved;
                settingsError = settingsOutcome.SettingsError ?? settingsOutcome.Error;
                if (settingsOutcome.SettingsSaved) committedSettings = nextSettings;
            }
            else
            {
                settingsError = settingsSaved ? null : outcome.Error;
            }

            bool switched = false;
            lock (gate)
            {
                if (!disposed && snapshot.Epoch == dayEpoch && dayLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing)
                {
                    CurrentDate = date;
                    Day = targetRead.Value;
                    durableDaySignature = DayContentSignature(Day);
                    dayLoadStatus = targetRead.Status;
                    dayLoadError = null;
                    dayEpoch++;
                    lastAppliedSequence = 0;
                    lastSavedAtSequence = 0;
                    LastSavedAt = null; // 已保存时间属于旧日，不能沿用到新日期。
                    LastError = null;
                    dayDirtyRevision = 0; // 旧日正文已确认落盘或是未改动的空档，不能把标记带到新日期。
                    if (committedSettings is not null && settingsSaved)
                    {
                        Settings.LastDate = committedSettings.LastDate;
                        settingsDirtyRevision = 0;
                    }
                    else if (!settingsSaved)
                    {
                        changeRevision++;
                        settingsDirtyRevision = changeRevision;
                    }
                    if (dayDirtyRevision == 0 && settingsDirtyRevision == 0)
                        durableRevision = Math.Max(durableRevision, snapshot.Revision);
                    if (settingsSaved)
                    {
                        SetSaveStatusLocked(HomeworkSavePhase.Idle, date, null, null);
                    }
                    else
                    {
                        LastError = "当天作业内容已保存；作业设置未能保存：" + (settingsError ?? outcome.SettingsError ?? outcome.Error ?? "请重试。");
                        SetSaveStatusLocked(HomeworkSavePhase.Failed, date, null, LastError);
                        logger.Warning("作业设置保存失败：" + LastError);
                    }
                    switched = true;
                }
            }
            moved = switched;
            if (switched)
            {
                // 先释放过渡态、再发布新代：UI 收到 Changed 重建控件时看到的是可编辑的新代。
                ReleaseTransition(true);
                RaiseOnUiThread(SaveStatusChanged);
                RaiseChanged();
            }
            else
            {
                RaiseOnUiThread(SaveStatusChanged);
                RaiseOnUiThread(SaveStateChanged);
            }
            return switched;
        }
        finally
        {
            ReleaseTransition(moved);
        }
    }

    /// <summary>只计算相邻日期，不修改会话；越出 DateOnly 表示范围时返回 false。</summary>
    public static bool TryMoveDate(DateOnly date, int delta, out DateOnly target)
    {
        var candidate = (long)date.DayNumber + delta;
        if (candidate < DateOnly.MinValue.DayNumber || candidate > DateOnly.MaxValue.DayNumber)
        {
            target = default;
            return false;
        }

        target = DateOnly.FromDayNumber((int)candidate);
        return true;
    }

    public bool MoveDays(int delta) => MoveDaysAsync(delta).GetAwaiter().GetResult();

    /// <summary>相对日期在导航队列内按已提交日期计算：连续按下一页不会都相对旧日期算到同一天。</summary>
    public async Task<bool> MoveDaysAsync(int delta)
    {
        var notified = !disposed;
        if (notified)
        {
            RaiseNavigationEvent(NavigationStarting);
            RaiseNavigationEvent(NavigationInputCommitted);
        }
        try
        {
            await navigationTurn.WaitAsync().ConfigureAwait(false);
            try
            {
                DateOnly target;
                lock (gate)
                {
                    if (!TryMoveDate(CurrentDate, delta, out target))
                        return false;
                }
                return await GoToDayCoreAsync(target).ConfigureAwait(false);
            }
            finally { navigationTurn.Release(); }
        }
        finally
        {
            if (notified) RaiseNavigationEvent(NavigationFinished);
        }
    }

    public void GoToToday() => GoToTodayAsync().GetAwaiter().GetResult();

    public Task<bool> GoToTodayAsync() => GoToDayAsync(DateOnly.FromDateTime(DateTime.Today));

    /// <summary>同一会话同时只允许一个导出批次；快照在锁内复制，租约跨越后续 await。</summary>
    internal BoardExportLease? TryBeginExport(CancellationToken cancellationToken, out string? refusal)
    {
        lock (gate)
        {
            if (disposed)
            {
                refusal = "作业看板已停用。";
                return null;
            }

            if (stopFrozen)
            {
                refusal = "正在准备停机，不能开始新的导出。";
                return null;
            }

            if (activeExport is not null)
            {
                refusal = "已有导出正在进行，请等待完成或先取消。";
                return null;
            }

            refusal = null;
            var lease = new BoardExportLease(this, CapturePresentationLocked(), cancellationToken);
            activeExport = lease;
            return lease;
        }
    }

    internal void ReleaseExport(BoardExportLease lease)
    {
        lock (gate)
        {
            if (ReferenceEquals(activeExport, lease))
            {
                activeExport = null;
            }
        }
    }

    /// <summary>看板屏幕实例读取锁内一致的展示快照。</summary>
    internal BoardPresentationSnapshot CapturePresentationSnapshot()
    {
        lock (gate)
        {
            return CapturePresentationLocked();
        }
    }

    /// <summary>调用方必须持有 gate。快照中的 runs 全部重新分配，导出期间的编辑不可能改到它。</summary>
    private BoardPresentationSnapshot CapturePresentationLocked()
    {
        var settings = Settings;
        var items = new List<BoardItem>();
        foreach (var subjectId in settings.VisibleSubjects)
        {
            var entry = Day.Entry(subjectId);
            var runs = new List<RichRun>();
            if (entry is not null)
            {
                foreach (var run in entry.Runs)
                {
                    runs.Add(new RichRun
                    {
                        Text = run.Text,
                        Bold = run.Bold,
                        Color = run.Color,
                        Highlight = run.Highlight,
                        Scale = run.Scale,
                    });
                }
            }

            items.Add(new BoardItem(subjectId, SubjectCatalog.DisplayName(settings, subjectId), runs));
        }

        return new BoardPresentationSnapshot(CurrentDate, items, settings.Template, settings.FontScale,
            settings.ShowHeader, settings.ShowExitButton, settings.AllowSwipeDate, settings.TargetScreenIndex,
            settings.ClassName?.Trim() ?? string.Empty);
    }

    public void SetTemplate(string template)
    {
        var normalized = LayoutTemplates.Normalize(template);
        CancellationTokenSource? previous = null;
        lock (gate)
        {
            if (!CanMutateLocked())
            {
                return;
            }

            Settings.Template = normalized;
            Day.Template = normalized;
            previous = NormalizeAfterMutationLocked();
            dayDirtyRevision = changeRevision;
        }

        CancelQuietly(previous);
        RaiseChanged();
        RaiseOnUiThread(SaveStatusChanged);
    }

    public bool ToggleSubject(string subjectId)
    {
        if (!CanMutate() || !SubjectCatalog.IsKnown(Settings, subjectId))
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
    /// 科目修改的校验 + 写设置 + 归一必须在同一把 gate 里完成：后台防抖快照可能正在写设置；
    /// 若与 UI 线程的修改交错，刚改的名字或刚加的科目会被旧副本覆盖而丢失。
    /// </summary>
    private bool ApplySubjectChange(Func<string?> change)
    {
        string? error;
        CancellationTokenSource? previous = null;
        lock (gate)
        {
            if (!CanMutateLocked())
            {
                return false;
            }

            error = change();
            if (error is null)
            {
                LastError = null;
                previous = NormalizeAfterMutationLocked();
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

        CancelQuietly(previous);
        RaiseChanged();
        RaiseOnUiThread(SaveStatusChanged);
        return true;
    }

    public void UpdateSettings(Action<BoardSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        CancellationTokenSource? previous;
        lock (gate)
        {
            if (!CanMutateLocked())
            {
                return;
            }

            mutate(Settings);
            previous = NormalizeAfterMutationLocked();
        }

        CancelQuietly(previous);
        RaiseChanged();
        RaiseOnUiThread(SaveStatusChanged);
    }

    /// <summary>
    /// 调用方必须持有 gate：归一设置、整理当天条目并安排一次新的防抖快照。
    /// 返回上一次待写入的令牌源，调用方应在释放 gate 之后再 Cancel。
    /// </summary>
    private CancellationTokenSource? NormalizeAfterMutationLocked()
    {
        Settings.Normalize();
        Day.EnsureEntries(Settings.VisibleSubjects);
        changeRevision++;
        settingsDirtyRevision = changeRevision;
        return ScheduleDebouncedSaveLocked();
    }

    /// <summary>兼容同步调用。UI 应等待 SaveAsync；状态锁内只捕获不可变快照。</summary>
    public void Save() => SaveAsync().GetAwaiter().GetResult();

    /// <summary>立即保存当前快照；磁盘写入由实例单写者串行完成，期间新输入可继续并会自动排队。</summary>
    public async Task SaveAsync()
    {
        CancellationTokenSource? pending;
        Task<SaveOutcome> pendingSave;
        SaveSnapshot snapshot;
        lock (gate)
        {
            if (!CanMutateLocked()) return;
            pending = debounce;
            debounce = null;
            snapshot = CaptureSnapshotLocked();
            pendingSave = EnqueueSaveLocked(snapshot);
        }

        CancelQuietly(pending);
        var outcome = await pendingSave.ConfigureAwait(false);
        lock (gate)
        {
            if (snapshot.Epoch == dayEpoch) ApplySaveOutcomeLocked(snapshot, outcome);
        }
        RaiseOnUiThread(SaveStatusChanged);
        RaiseOnUiThread(SaveStateChanged);
    }

    /// <summary>兼容同步重试入口。</summary>
    public bool RetrySave() => RetrySaveAsync().GetAwaiter().GetResult();

    /// <summary>保存失败后立即重试，返回本次最新修订是否已完整保存。</summary>
    public async Task<bool> RetrySaveAsync()
    {
        if (!CanMutate()) return false;
        await SaveAsync().ConfigureAwait(false);
        return SaveStatus.Phase == HomeworkSavePhase.Saved;
    }

    /// <summary>当前日期是否处于真实磁盘冲突；只读查询，不重试也不更改写保护。</summary>
    public HomeworkStore.ConflictInfo? Conflict
    {
        get { lock (gate) return store.GetConflictInfo(CurrentDate); }
    }

    public bool HasConflict => Conflict is not null;

    /// <summary>UI只读刷新不得等待在途磁盘写入占用的存储锁；观察不到时由刷新调用方保留既有显示。</summary>
    internal bool TryObserveConflictWithoutBlocking(out bool blocked)
    {
        blocked = false;
        lock (gate)
        {
            return !disposed && store.TryObserveBlockedConflict(CurrentDate, out blocked);
        }
    }

    /// <summary>内存完整草稿的只读呈现，包含日期、可见性、科目、文本及每段样式；磁盘原文由 Conflict 提供。</summary>
    public string LocalDraftPreview
    {
        get
        {
            lock (gate)
            {
                var text = new System.Text.StringBuilder();
                text.Append("内存草稿（尚未落盘）  日期 ").Append(Day.Date)
                    .Append("  班级 ").AppendLine(Day.ClassName);
                foreach (var entry in Day.Entries)
                {
                    text.Append(entry.Visible ? "[显示] " : "[隐藏] ")
                        .Append(SubjectCatalog.DisplayName(Settings, entry.SubjectId)).Append("：").AppendLine();
                    if (entry.Runs.Count == 0) { text.AppendLine("  （空）"); continue; }
                    foreach (var run in entry.Runs)
                    {
                        var style = new List<string>();
                        if (run.Bold) style.Add("粗体");
                        if (!string.IsNullOrWhiteSpace(run.Color)) style.Add("颜色 " + run.Color);
                        if (!string.IsNullOrWhiteSpace(run.Highlight)) style.Add("高亮 " + run.Highlight);
                        if (Math.Abs(run.Scale - 1.0) > 0.0001) style.Add("字号倍率 " + run.Scale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
                        text.Append("  「").Append(run.Text).Append("」");
                        if (style.Count > 0) text.Append("（").Append(string.Join("，", style)).Append("）");
                        text.AppendLine();
                    }
                }
                return text.ToString();
            }
        }
    }

    private static HomeworkDay CloneDraft(HomeworkDay day) => new()
    {
        SchemaVersion = day.SchemaVersion,
        Date = day.Date,
        ClassName = day.ClassName,
        Template = day.Template,
        UpdatedAt = day.UpdatedAt,
        Entries = day.Entries.Select(entry => new HomeworkEntry
        {
            SubjectId = entry.SubjectId,
            Visible = entry.Visible,
            Runs = entry.Runs.Select(run => new RichRun
            {
                Text = run.Text, Bold = run.Bold, Color = run.Color, Highlight = run.Highlight, Scale = run.Scale,
            }).ToList(),
        }).ToList(),
    };

    /// <summary>另存当前内存草稿到独立文件并回读验证；取消或失败不修改草稿、不解除冲突、不退出。</summary>
    public async Task<(bool Saved, string? Path, string? Error)> SaveLocalDraftCopyAsync(string? destinationPath = null)
    {
        HomeworkDay draft;
        string destination;
        lock (gate)
        {
            if (disposed) return (false, null, "会话已退出，不能另存草稿。");
            if (SaveStatus.Phase == HomeworkSavePhase.Pending) return (false, null, "仍有保存在进行，请等它结束后再另存当前草稿。");
            draft = CloneDraft(Day);
            destination = string.IsNullOrWhiteSpace(destinationPath) ? store.SuggestedConflictDraftPath(CurrentDate) : destinationPath;
        }
        return await Task.Run(() =>
        {
            var saved = store.TrySaveDraftCopy(draft, destination, out var path, out var error);
            return (saved, path, error);
        }).ConfigureAwait(false);
    }

    /// <summary>确认前独占会话过渡并由store逐字节重核；写成功才交接为已保存正文，失败/停机/换日不丢草稿或保护。</summary>
    public async Task<bool> ConfirmConflictRecoveryAsync()
    {
        DateOnly date;
        long expectedRevision;
        string expectedFingerprint;
        long startEpoch, startRevision, startDayDirty, startSettingsDirty;
        string startDaySignature;
        var transitionCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (disposed || stopFrozen || transitionInProgress) { LastError = "当前不能确认恢复。"; return false; }
            if (SaveStatus.Phase == HomeworkSavePhase.Pending) { LastError = "仍有旧保存在进行，暂不能确认恢复。"; return false; }
            var conflict = store.GetConflictInfo(CurrentDate);
            if (conflict is null) { LastError = "当前日期没有可确认的冲突。"; return false; }
            date = CurrentDate;
            expectedRevision = conflict.Revision;
            expectedFingerprint = conflict.Fingerprint;
            startEpoch = dayEpoch;
            startRevision = changeRevision;
            startDayDirty = dayDirtyRevision;
            startSettingsDirty = settingsDirtyRevision;
            startDaySignature = DayContentSignature(Day);
            transitionInProgress = true;
            activeTransition = transitionCompletion.Task;
        }

        var committed = false;
        bool saved;
        try
        {
            var step = await Task.Run(() =>
            {
                lock (gate)
                {
                    if (disposed || stopFrozen || !transitionInProgress || !ReferenceEquals(activeTransition, transitionCompletion.Task)
                        || date != CurrentDate || startEpoch != dayEpoch || startRevision != changeRevision
                        || startDayDirty != dayDirtyRevision || startSettingsDirty != settingsDirtyRevision
                        || !string.Equals(startDaySignature, DayContentSignature(Day), StringComparison.Ordinal))
                    {
                        return new ConfirmStep(false, "当前会话状态或草稿在确认等待期间发生变化，未写入；草稿仍在内存，冲突保护未解除。", null, null);
                    }
                    if (!store.TryConfirmConflictRecovery(date, Day, expectedRevision, expectedFingerprint, out var error))
                        return new ConfirmStep(false, error ?? "确认恢复未写入；草稿仍在内存，冲突保护未解除。", null, null);

                    // 写入、回读与保护解除已由 store 在同一闸门内完成。此时才在会话独占过渡内交接正文代次。
                    dayEpoch++;
                    dayDirtyRevision = 0;
                    durableDaySignature = DayContentSignature(Day);
                    lastAppliedSequence = 0;
                    lastSavedAtSequence = 0;
                    LastSavedAt = DateTimeOffset.Now;
                    if (settingsDirtyRevision == 0)
                    {
                        LastError = null;
                        durableRevision = Math.Max(durableRevision, changeRevision);
                        SetSaveStatusLocked(HomeworkSavePhase.Saved, date, LastSavedAt, null);
                        return new ConfirmStep(true, null, null, null);
                    }

                    // 正文已确认落盘；只把仍然脏的设置放进同一单写泵继续写，不能借用另一个日期的 SaveAsync。
                    var snapshot = CaptureSnapshotLocked();
                    var pendingSettings = EnqueueSaveLocked(snapshot);
                    return new ConfirmStep(true, null, snapshot, pendingSettings);
                }
            }).ConfigureAwait(false);

            if (!step.Committed)
            {
                lock (gate) LastError = step.Error;
                saved = false;
            }
            else
            {
                committed = true;
                if (step.PendingSettings is null)
                {
                    saved = true;
                }
                else
                {
                    var outcome = await step.PendingSettings.ConfigureAwait(false);
                    lock (gate)
                    {
                        if (step.Snapshot!.Epoch == dayEpoch) ApplySaveOutcomeLocked(step.Snapshot, outcome);
                        saved = SaveStatus.Phase == HomeworkSavePhase.Saved;
                    }
                }
            }
        }
        finally
        {
            bool released = false;
            lock (gate)
            {
                if (transitionInProgress && ReferenceEquals(activeTransition, transitionCompletion.Task))
                {
                    transitionInProgress = false;
                    activeTransition = null;
                    released = true;
                }
            }
            transitionCompletion.TrySetResult(committed);
            if (released)
            {
                RaiseOnUiThread(SaveStatusChanged);
                RaiseOnUiThread(SaveStateChanged);
                RaiseOnUiThread(Changed);
            }
        }
        return saved;
    }

    /// <summary>
    /// 用户明确放弃当前内存草稿，仅把授权日期正文重载为核对过的外部版本。
    /// 过渡期间拒绝编辑/切日/重复进入；读盘、冲突交接和正文代次更新均核对所有权。
    /// 外部已被删除时首次调用只告知缺失并要求单独确认 acceptExternalDeletion；未确认前不清草稿或保护。
    /// 设置对象与未保存设置始终保留；成功交接后仅清理该日期正文脏标记。
    /// </summary>
    public async Task<bool> ReloadAfterConflictAsync(bool acceptExternalDeletion = false)
    {
        DateOnly date;
        long expectedRevision;
        string expectedFingerprint;
        long startEpoch, startRevision, startDayDirty, startSettingsDirty;
        string startDaySignature;
        var transitionCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (disposed || stopFrozen || transitionInProgress) { LastError = "当前不能重新载入冲突文件。"; return false; }
            if (SaveStatus.Phase == HomeworkSavePhase.Pending) { LastError = "仍有保存在进行，暂不能重新载入。"; return false; }
            var conflict = store.GetConflictInfo(CurrentDate);
            if (conflict is null) { LastError = "当前日期没有可重新载入的冲突。"; return false; }
            date = CurrentDate;
            expectedRevision = conflict.Revision;
            expectedFingerprint = conflict.Fingerprint;
            startEpoch = dayEpoch;
            startRevision = changeRevision;
            startDayDirty = dayDirtyRevision;
            startSettingsDirty = settingsDirtyRevision;
            startDaySignature = DayContentSignature(Day);
            transitionInProgress = true;
            activeTransition = transitionCompletion.Task;
        }

        var loaded = false;
        CancellationTokenSource? previousDebounce = null;
        try
        {
            var candidate = await Task.Run(() => store.ReadConflictReloadCandidate(date, expectedRevision, expectedFingerprint)).ConfigureAwait(false);
            if (candidate.Fingerprint is null || candidate.Status is not (HomeworkReadStatus.Valid or HomeworkReadStatus.Missing))
            {
                lock (gate) LastError = candidate.Error ?? "外部文件当前不可作为有效作业重新载入；草稿仍在内存，写保护仍保留。";
                return false;
            }
            if (candidate.IsMissing && !acceptExternalDeletion)
            {
                lock (gate)
                {
                    LastError = "外部文件已被删除，没有可重新载入的正文。再次确认接受外部删除并放弃当前日期的内存草稿后，才会清除保护并显示为空；在此之前草稿与写保护保持不变。";
                }
                return false;
            }

            lock (gate)
            {
                if (disposed || stopFrozen || !transitionInProgress || !ReferenceEquals(activeTransition, transitionCompletion.Task)
                    || date != CurrentDate || startEpoch != dayEpoch || startRevision != changeRevision
                    || startDayDirty != dayDirtyRevision || startSettingsDirty != settingsDirtyRevision
                    || !string.Equals(startDaySignature, DayContentSignature(Day), StringComparison.Ordinal))
                {
                    LastError = "当前会话状态或草稿在重新载入等待期间发生变化，未采用外部候选；草稿仍在内存，冲突保护未解除。";
                    return false;
                }
                if (!store.TryCommitConflictReload(date, expectedRevision, expectedFingerprint, candidate, out var error, out var archivedBackupPath))
                {
                    LastError = error ?? "重新载入交接失败；草稿仍在内存，冲突保护未解除。";
                    return false;
                }

                // 只在成功交接后更新正文代次。Settings 是同一对象，设置修订/失败信息不在这里清除。
                CurrentDate = date;
                Day = candidate.Value ?? HomeworkDay.Create(date, Settings.ClassName, Settings.VisibleSubjects, Settings.Template);
                // 与常规 ReadDay 共用无副作用的内存规范化；candidate/磁盘指纹仍是原始磁盘版本。
                HomeworkStore.NormalizeLoadedDay(Day, Settings);
                dayLoadStatus = candidate.IsMissing ? HomeworkReadStatus.Missing : HomeworkReadStatus.Valid;
                dayLoadError = null;
                dayEpoch++;
                dayDirtyRevision = 0;
                durableDaySignature = DayContentSignature(Day);
                lastAppliedSequence = 0;
                lastSavedAtSequence = 0;
                LastSavedAt = null;
                LastArchivedBackupPath = archivedBackupPath;
                loaded = true;
                transitionInProgress = false;
                if (ReferenceEquals(activeTransition, transitionCompletion.Task)) activeTransition = null;
                if (settingsDirtyRevision == 0)
                {
                    LastError = null;
                    durableRevision = Math.Max(durableRevision, changeRevision);
                    SetSaveStatusLocked(HomeworkSavePhase.Idle, date, null, null);
                }
                else
                {
                    // 旧设置保存失败信息与脏修订继续保留；正文代次已经提交并解除冲突，再沿现有防抖队列只写仍脏的设置。
                    previousDebounce = ScheduleDebouncedSaveLocked();
                }
                transitionCompletion.TrySetResult(true);
            }
            return true;
        }
        finally
        {
            bool released = false;
            lock (gate)
            {
                if (transitionInProgress && ReferenceEquals(activeTransition, transitionCompletion.Task))
                {
                    transitionInProgress = false;
                    activeTransition = null;
                    released = true;
                }
            }
            if (!transitionCompletion.Task.IsCompleted) transitionCompletion.TrySetResult(loaded);
            CancelQuietly(previousDebounce);
            if (released || loaded)
            {
                RaiseOnUiThread(SaveStatusChanged);
                RaiseOnUiThread(SaveStateChanged);
                RaiseOnUiThread(Changed);
            }
        }
    }

    /// <summary>仅测试：快照已被捕获并按序入队、写盘泵即将执行前调用（参数为快照序号）。同步点阻塞写泵，不等同于写盘后等待。</summary>
    internal Action<long>? BeforeSaveJobForTests { get; set; }

    /// <summary>
    /// 单写者泵：普通快照按入队顺序执行；抽到仍在测试钩子中（尚未取得写许可）的旧快照时会先继续寻找已获准的更新快照。
    /// 任何快照真正进入 Work 前登记序号，旧快照回到泵里若已有更新快照开始写，则只返回“已被取代”，绝不覆盖新版本。
    /// </summary>
    private async Task PumpSaveQueueAsync()
    {
        while (true)
        {
            SaveJob? job = null;
            lock (gate)
            {
                if (saveQueue.Count == 0)
                {
                    savePumpRunning = false;
                    return;
                }

                for (var node = saveQueue.First; node is not null; node = node.Next)
                {
                    if (!node.Value.Admitted.Task.IsCompleted) continue;
                    job = node.Value;
                    saveQueue.Remove(node);
                    break;
                }
            }

            if (job is null)
            {
                await saveAdmissionSignal.WaitAsync().ConfigureAwait(false);
                continue;
            }

            SaveOutcome outcome;
            try
            {
                if (job.HookError is { } hookError)
                    throw new InvalidOperationException("保存前测试钩子异常：" + hookError.Message, hookError);
                bool superseded = false;
                lock (gate)
                {
                    if (job.SnapshotSequence > 0)
                    {
                        if (job.SnapshotSequence <= lastStartedSaveSequence)
                            superseded = true;
                        else
                            lastStartedSaveSequence = job.SnapshotSequence;
                    }
                }

                outcome = superseded
                    ? new SaveOutcome(false, false, "该旧快照已被更新的保存取代，未重复写入旧版本。", null, null, null)
                    : job.Work();
            }
            catch (Exception ex)
            {
                logger.Error("作业保存任务异常：" + ex.Message, ex);
                outcome = new SaveOutcome(false, false, ex.Message, null, ex.Message, ex.Message);
            }
            job.Completion.TrySetResult(outcome);
        }
    }

    private Task<SaveOutcome> EnqueueSaveLocked(SaveSnapshot snapshot)
        => EnqueueSaveJobLocked(() => SaveCore(snapshot), snapshot.Sequence);

    private Task<SaveOutcome> EnqueueLastDateSettingsLocked(BoardSettings nextSettings)
    {
        return EnqueueSaveJobLocked(() =>
        {
            string? error = null;
            try
            {
                if (store.TrySaveSettings(nextSettings, out error))
                    return new SaveOutcome(true, true, null, DateTimeOffset.Now, null, null);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                logger.Error("作业设置保存异常：" + ex.Message, ex);
            }
            return new SaveOutcome(true, false, error, null, null, error);
        }, 0);
    }

    private Task<SaveOutcome> EnqueueSaveJobLocked(Func<SaveOutcome> work, long snapshotSequence)
    {
        var job = new SaveJob(work, snapshotSequence);
        saveQueue.AddLast(job);
        var hook = BeforeSaveJobForTests;
        if (snapshotSequence > 0 && hook is not null)
        {
            // 钩子在取得写许可之前运行：此任务暂停不会占住泵线程，后面已获准的快照可以先提交并推进 lastStartedSaveSequence。
            _ = Task.Run(() =>
            {
                try { hook(snapshotSequence); }
                catch (Exception ex) { job.HookError = ex; }
                finally
                {
                    job.Admitted.TrySetResult();
                    saveAdmissionSignal.Release();
                }
            });
        }
        else
        {
            job.Admitted.TrySetResult();
        }

        if (!savePumpRunning)
        {
            savePumpRunning = true;
            _ = Task.Run(PumpSaveQueueAsync);
        }
        return job.Completion.Task;
    }

    private sealed class SaveJob
    {
        internal SaveJob(Func<SaveOutcome> work, long snapshotSequence)
        {
            Work = work;
            SnapshotSequence = snapshotSequence;
            Completion = new TaskCompletionSource<SaveOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal Func<SaveOutcome> Work { get; }
        internal long SnapshotSequence { get; }
        internal TaskCompletionSource<SaveOutcome> Completion { get; }
        internal TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Exception? HookError { get; set; }
    }

    /// <summary>
    /// 保存一份显式快照：日期、Day、Settings 全部由调用方传入，不再读会话的可变字段。
    /// 这样后台任务不可能把“新日期 + 旧 Day”之类的混合状态写进磁盘。
    /// 单写者线程独占本方法；不读写会话的活对象或代次。
    /// </summary>
    private SaveOutcome SaveCore(SaveSnapshot snapshot)
    {
        var daySaved = !snapshot.DayDirty;
        var settingsSaved = !snapshot.SettingsDirty;
        DateTimeOffset? savedAt = null;
        string? error = null;
        string? dayErrorDetail = null;
        string? settingsErrorDetail = null;

        if (snapshot.DayDirty)
        {
            try
            {
                if (store.TrySaveDay(snapshot.Day, out var dayError))
                {
                    daySaved = true;
                    savedAt = DateTimeOffset.Now;
                }
                else
                {
                    dayErrorDetail = dayError;
                    error = dayError;
                    logger.Warning("作业数据保存失败：" + dayError);
                }
            }
            catch (Exception ex)
            {
                dayErrorDetail = ex.Message;
                error = ex.Message;
                logger.Error("作业数据保存异常：" + ex.Message, ex);
            }
        }

        if (snapshot.SettingsDirty)
        {
            if (snapshot.Settings.RememberLastDate) snapshot.Settings.LastDate = HomeworkDay.Format(snapshot.Date);
            // 仅 LastDate 的下一次目标值由 GoToDay 单独先写候选；这里仍写本次快照的完整设置。
            try
            {
                if (store.TrySaveSettings(snapshot.Settings, out var settingsError))
                {
                    settingsSaved = true;
                    savedAt ??= DateTimeOffset.Now;
                }
                else
                {
                    settingsErrorDetail = settingsError;
                    error ??= settingsError;
                    logger.Warning("作业设置保存失败：" + settingsError);
                }
            }
            catch (Exception ex)
            {
                settingsErrorDetail = ex.Message;
                error ??= ex.Message;
                logger.Error("作业设置保存异常：" + ex.Message, ex);
            }
        }

        return new SaveOutcome(daySaved, settingsSaved, error, savedAt, dayErrorDetail, settingsErrorDetail);
    }

    private void ApplySaveOutcomeLocked(SaveSnapshot snapshot, SaveOutcome outcome)
    {
        if (snapshot.Epoch != dayEpoch) return;
        // 写泵按捕获顺序完成，但各等待者的续体可能乱序恢复：只有比已应用回调更新的快照才能推进状态。
        // 旧回调绝不能回退 durableDaySignature、抹掉更新修订的脏标记或覆盖新的 LastSavedAt。
        if (snapshot.Sequence <= lastAppliedSequence) return;
        lastAppliedSequence = snapshot.Sequence;
        if (snapshot.DayDirty && outcome.DaySaved && snapshot.Revision >= dayDirtyRevision)
        {
            dayDirtyRevision = 0;
            durableDaySignature = snapshot.DaySignature;
        }
        if (outcome.SavedAt is { } savedAt && snapshot.Sequence > lastSavedAtSequence)
        {
            LastSavedAt = savedAt;
            lastSavedAtSequence = snapshot.Sequence;
        }
        if (snapshot.SettingsDirty && outcome.SettingsSaved && snapshot.Revision >= settingsDirtyRevision && settingsDirtyRevision > 0)
        {
            settingsDirtyRevision = 0;
        }
        if (dayDirtyRevision == 0 && settingsDirtyRevision == 0)
            durableRevision = Math.Max(durableRevision, snapshot.Revision);

        var stillLatest = snapshot.Revision == changeRevision;
        if (!stillLatest)
        {
            // 旧快照晚返回只能推进它实际写入且仍是最新的类别，不能把更新编辑的 Pending 改成 Saved。
            if (outcome.Error is not null && snapshot.Revision >= durableRevision) LastError = outcome.Error;
            return;
        }

        if (outcome.DaySaved && outcome.SettingsSaved && dayDirtyRevision == 0 && settingsDirtyRevision == 0)
        {
            LastError = null;
            SetSaveStatusLocked(HomeworkSavePhase.Saved, snapshot.Date, outcome.SavedAt, null);
        }
        else
        {
            LastError = outcome.Error ?? "保存失败。";
            SetSaveStatusLocked(HomeworkSavePhase.Failed, snapshot.Date, LastSavedAt, LastError);
        }
    }

    /// <summary>把一次状态变化包成不可变快照；调用方必须持有 gate。</summary>
    private void SetSaveStatusLocked(HomeworkSavePhase phase, DateOnly date, DateTimeOffset? savedAt, string? error)
    {
        Volatile.Write(ref saveStatus, new HomeworkSaveStatus(phase, date, savedAt, error, saveStatus.Version + 1));
    }

    /// <summary>调用方必须持有 gate。复制 Day/Settings，之后 UI 的编辑或下一次设置修改不会污染这次保存。</summary>
    private SaveSnapshot CaptureSnapshotLocked()
    {
        var signature = DayContentSignature(Day);
        return new SaveSnapshot(CurrentDate, dayEpoch, CloneDay(Day), CloneSettings(Settings), changeRevision,
            dayDirtyRevision > 0 || !string.Equals(signature, durableDaySignature, StringComparison.Ordinal),
            settingsDirtyRevision > 0, signature, ++snapshotSequence);
    }

    private static string DayContentSignature(HomeworkDay day)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(day.ClassName).Append('\u001e').Append(day.Template).Append('\u001e');
        foreach (var entry in day.Entries)
        {
            if (entry.Runs.Count == 0) continue;
            builder.Append(entry.SubjectId).Append('\u001f').Append(entry.Visible ? '1' : '0');
            foreach (var run in entry.Runs)
            {
                builder.Append('\u001d').Append(run.Bold ? '1' : '0').Append('\u001c').Append(run.Color ?? string.Empty)
                    .Append('\u001c').Append(run.Highlight ?? string.Empty).Append('\u001c')
                    .Append(run.Scale.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
                    .Append('\u001c').Append(run.Text.Length).Append(':').Append(run.Text);
            }
        }
        return builder.ToString();
    }

    private static HomeworkDay CloneDay(HomeworkDay source)
    {
        var clone = new HomeworkDay
        {
            SchemaVersion = source.SchemaVersion,
            Date = source.Date,
            ClassName = source.ClassName,
            Template = source.Template,
            UpdatedAt = source.UpdatedAt,
        };

        foreach (var entry in source.Entries)
        {
            var entryCopy = new HomeworkEntry
            {
                SubjectId = entry.SubjectId,
                Visible = entry.Visible,
            };
            foreach (var run in entry.Runs)
            {
                entryCopy.Runs.Add(new RichRun
                {
                    Text = run.Text,
                    Bold = run.Bold,
                    Color = run.Color,
                    Highlight = run.Highlight,
                    Scale = run.Scale,
                });
            }

            clone.Entries.Add(entryCopy);
        }

        return clone;
    }

    private static BoardSettings CloneSettings(BoardSettings source)
    {
        var clone = new BoardSettings
        {
            SchemaVersion = source.SchemaVersion,
            ClassName = source.ClassName,
            EnabledSubjects = source.EnabledSubjects?.ToList() ?? [],
            SubjectNames = source.SubjectNames is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(source.SubjectNames, StringComparer.Ordinal),
            Template = source.Template,
            FontScale = source.FontScale,
            TargetScreenIndex = source.TargetScreenIndex,
            AlwaysOnTop = source.AlwaysOnTop,
            ShowExitButton = source.ShowExitButton,
            AllowSwipeDate = source.AllowSwipeDate,
            ShowHeader = source.ShowHeader,
            RememberLastDate = source.RememberLastDate,
            LastDate = source.LastDate,
        };

        if (source.CustomSubjects is not null)
        {
            foreach (var custom in source.CustomSubjects)
            {
                if (custom is null)
                {
                    continue;
                }

                clone.CustomSubjects.Add(new CustomSubject { Id = custom.Id, Name = custom.Name });
            }
        }

        return clone;
    }

    /// <summary>数据变化通知，订阅者会整体重建页面控件。</summary>
    private void RaiseChanged() => RaiseOnUiThread(Changed);

    /// <summary>导航预交接必须同步完成（不能 Post）：由 UI 线程处理组合输入、刷新缓冲区并冻结后才能捕获旧日快照。</summary>
    private void RaiseNavigationEvent(EventHandler? handler)
    {
        if (handler is null || disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            InvokeHandlers(handler);
            return;
        }
        try
        {
            Dispatcher.UIThread.Invoke(() => { if (!disposed) InvokeHandlers(handler); });
        }
        catch (Exception ex)
        {
            logger.Warning("导航预交接投递失败：" + ex.Message);
        }
    }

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
        lock (gate)
        {
            if (!CanMutateLocked())
            {
                return;
            }

            changeRevision++;
            dayDirtyRevision = changeRevision;
            previous = ScheduleDebouncedSaveLocked();
        }

        CancelQuietly(previous);
        RaiseOnUiThread(SaveStatusChanged);
    }

    /// <summary>调用方持有 gate：只重置定时器和状态，不在每次按键时深拷贝全文；返回旧令牌在锁外取消。</summary>
    private CancellationTokenSource? ScheduleDebouncedSaveLocked()
    {
        if (!CanMutateLocked())
        {
            return null;
        }

        var previous = debounce;
        var current = new CancellationTokenSource();
        debounce = current;
        SetSaveStatusLocked(HomeworkSavePhase.Pending, CurrentDate, LastSavedAt, null);
        // fire-and-forget：DebouncedSaveAsync 内部整体 try/catch/finally，不会留下未观察异常。
        scheduledSaves.RemoveAll(task => task.IsCompleted);
        scheduledSaves.Add(DebouncedSaveAsync(current));
        return previous;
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
        SaveSnapshot? snapshot = null;
        Task<SaveOutcome>? pendingSave = null;
        try
        {
            // 到期后由后台线程捕获快照：拷贝不在 UI 输入路径，也不在状态锁内做磁盘 I/O。
            await Task.Delay(saveDebounceDelay, cts.Token).ConfigureAwait(false);
            lock (gate)
            {
                if (disposed || stopFrozen || transitionInProgress || cts.IsCancellationRequested
                    || !ReferenceEquals(debounce, cts))
                    return;
                snapshot = CaptureSnapshotLocked();
                // 捕获与按序入队在同一 gate 临界区完成：释放锁后即使本任务被暂停，后来者也只能排在后面。
                pendingSave = EnqueueSaveLocked(snapshot);
            }

            var outcome = await pendingSave.ConfigureAwait(false);
            lock (gate)
            {
                if (ReferenceEquals(debounce, cts)) debounce = null;
                if (!disposed && snapshot.Epoch == dayEpoch) ApplySaveOutcomeLocked(snapshot, outcome);
            }

            RaiseOnUiThread(SaveStatusChanged);
            RaiseOnUiThread(SaveStateChanged);
        }
        catch (OperationCanceledException)
        {
            // 合并写盘：等待期间又有新编辑到达，本次取消属于正常流程。
        }
        catch (Exception ex)
        {
            logger.Warning("防抖保存异常：" + ex.Message);
            if (snapshot is not null)
            {
                lock (gate)
                {
                    if (!disposed && snapshot.Epoch == dayEpoch)
                    {
                        LastError = ex.Message;
                        if (snapshot.Revision == changeRevision)
                            SetSaveStatusLocked(HomeworkSavePhase.Failed, snapshot.Date, LastSavedAt, ex.Message);
                    }
                }
            }
            RaiseOnUiThread(SaveStatusChanged);
            RaiseOnUiThread(SaveStateChanged);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(debounce, cts)) debounce = null;
            }
            // 本任务独占这个令牌源（取消方只 Cancel 不 Dispose），这里安全释放。
            cts.Dispose();
        }
    }

    /// <summary>
    /// 冻结新修改、取消尚未落盘的防抖等待并等待已排队的保存任务退出，然后用最后一次已提交的活快照立即保存。
    /// 失败/超时/取消会解除冻结且不释放会话；成功则保持冻结，由 Stop/Dispose 只清理。
    /// </summary>
    internal async Task<ExtensionStopPreparationResult> PrepareForStopAsync(CancellationToken cancellationToken)
    {
        // 冻结前先在同一 UI 时刻交接可见输入；否则排队中的 TextChanged 在冻结后会被拒绝并回滚，最后保存漏掉刚键入的内容。
        RaiseNavigationEvent(StopPreparationStarting);
        CancellationTokenSource? pending;
        Task[] tasks;
        Task? transition;
        long generation = 0;
        bool hadUnsaved = false;
        bool readOnlyNoChanges = false;
        lock (gate)
        {
            if (disposed)
            {
                return ExtensionStopPreparationResult.Failed("作业看板会话已经释放，无法再保存。");
            }

            if (stopFrozen)
            {
                // 宿主 StopAsync 在真正清理前会再次确认已持久化；同一代已成功落盘则幂等成功。
                if (stopCommitted && changeRevision == durableRevision)
                    return stopPersistedChanges ? ExtensionStopPreparationResult.Persisted : ExtensionStopPreparationResult.NoChanges;
                return ExtensionStopPreparationResult.Failed("作业看板正在准备停机，请等待当前操作完成。");
            }

            var writable = IsDayWritableLocked() && settingsLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing;
            if (!writable)
            {
                // 只读不等于有未保存修改：确认无本地草稿、无待写任务时允许安全退出，不写任何字节，也不报告成功保存。
                var hasLocalDraft = changeRevision != durableRevision || dayDirtyRevision > 0 || settingsDirtyRevision > 0
                    || saveStatus.Phase == HomeworkSavePhase.Pending
                    || !string.Equals(DayContentSignature(Day), durableDaySignature, StringComparison.Ordinal);
                if (hasLocalDraft)
                {
                    return ExtensionStopPreparationResult.Failed(
                        "作业数据当前只读，但内存里仍有尚未保存的修改；已保留草稿并阻止退出，请先另存或恢复可写后重试。");
                }

                stopFrozen = true;
                stopCommitted = true;
                stopPersistedChanges = false;
                activeStopGeneration = ++stopPreparationSequence;
                pending = debounce;
                debounce = null;
                tasks = scheduledSaves.Where(task => !task.IsCompleted).ToArray();
                transition = activeTransition;
                readOnlyNoChanges = true;
            }
            else
            {
                stopFrozen = true;
                generation = ++stopPreparationSequence;
                activeStopGeneration = generation;
                pending = debounce;
                debounce = null;
                tasks = scheduledSaves.Where(task => !task.IsCompleted).ToArray();
                transition = activeTransition;
                hadUnsaved = changeRevision != durableRevision || dayDirtyRevision > 0 || settingsDirtyRevision > 0
                    || saveStatus.Phase is HomeworkSavePhase.Pending or HomeworkSavePhase.Failed
                    || !string.Equals(DayContentSignature(Day), durableDaySignature, StringComparison.Ordinal);
            }
        }

        CancelQuietly(pending);
        RaiseOnUiThread(StopPreparationChanged);
        try
        {
            if (tasks.Length > 0)
            {
                await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            // 停机准备必须等候在途切日完成：切日成功则最终快照覆盖新日，失败则覆盖旧日未保存修改，随后才允许解除服务。
            if (transition is not null)
            {
                await transition.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 只有调用方确实取消本次等待，才归为可重试的预算/取消失败；底层保存或切日任务自身
            // 独立抛出的取消是内部故障，应走下方通用异常分支记录并返回Failed，不能误骗调用方重试超时。
            CancelStopPreparationCore(readOnlyNoChanges ? null : generation);
            return ExtensionStopPreparationResult.TimedOut("等待在途保存或日期切换超时/已取消，作业仍保留在内存中。");
        }
        catch (Exception ex)
        {
            logger.Warning("等待在途保存失败：" + ex.Message);
            CancelStopPreparationCore(readOnlyNoChanges ? null : generation);
            return ExtensionStopPreparationResult.Failed("等待在途保存失败，作业仍保留在内存中，可重试。");
        }

        if (readOnlyNoChanges)
        {
            lock (gate)
            {
                var writableNow = IsDayWritableLocked() && settingsLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing;
                var dirtyNow = changeRevision != durableRevision || dayDirtyRevision > 0 || settingsDirtyRevision > 0
                    || saveStatus.Phase == HomeworkSavePhase.Pending
                    || !string.Equals(DayContentSignature(Day), durableDaySignature, StringComparison.Ordinal);
                if (writableNow)
                {
                    CancelStopPreparationCore(null);
                    return ExtensionStopPreparationResult.Failed("作业数据的可写状态在停机准备期间发生变化，请重新发起退出保存。");
                }
                if (dirtyNow)
                {
                    CancelStopPreparationCore(null);
                    return ExtensionStopPreparationResult.Failed("作业数据当前只读，但等待收尾期间发现尚未保存的修改；已保留草稿并阻止退出。");
                }
            }
            RaiseOnUiThread(SaveStatusChanged);
            return ExtensionStopPreparationResult.NoChanges;
        }

        CancellationTokenSource? latePending;
        SaveSnapshot snapshot;
        Task<SaveOutcome> finalSave;
        try
        {
            lock (gate)
            {
                if (disposed)
                {
                    return ExtensionStopPreparationResult.Failed("作业看板会话已经释放，无法再保存。");
                }

                // 所有权检查：被取消或被更新的准备取代后，旧任务不得再写入快照、不得重新冻结。
                if (!stopFrozen || activeStopGeneration != generation)
                {
                    return ExtensionStopPreparationResult.Failed("本次停机准备已被取消或已被更新的准备取代，未写入最后快照。");
                }

                latePending = debounce;
                debounce = null;
                snapshot = CaptureSnapshotLocked();
                // 最后快照排在队列尾部：仍在执行的更早写盘任务（包括已超时但未停下的旧准备）先完成，绝不并发覆盖。
                finalSave = EnqueueSaveLocked(snapshot);
            }
            CancelQuietly(latePending);
            var outcome = await finalSave.ConfigureAwait(false);
            bool ownerAfterSave;
            lock (gate)
            {
                ownerAfterSave = !disposed && stopFrozen && activeStopGeneration == generation;
                if (snapshot.Epoch == dayEpoch) ApplySaveOutcomeLocked(snapshot, outcome);
                if (ownerAfterSave && snapshot.Epoch == dayEpoch && outcome.DaySaved && outcome.SettingsSaved)
                {
                    stopCommitted = true;
                    stopPersistedChanges = hadUnsaved;
                }
            }
            RaiseOnUiThread(SaveStatusChanged);
            RaiseOnUiThread(SaveStateChanged);
            if (!ownerAfterSave)
            {
                return ExtensionStopPreparationResult.Failed("本次停机准备已超时、被取消或被更新的准备取代，未提交冻结状态。");
            }
            if (!outcome.DaySaved || !outcome.SettingsSaved)
            {
                CancelStopPreparationCore(generation);
                return ExtensionStopPreparationResult.Failed("最后修改未能完整保存，作业仍保留在内存中，可重试。");
            }

            return hadUnsaved ? ExtensionStopPreparationResult.Persisted : ExtensionStopPreparationResult.NoChanges;
        }
        catch (Exception ex)
        {
            logger.Error("停机准备保存异常：" + ex.Message, ex);
            CancelStopPreparationCore(generation);
            return ExtensionStopPreparationResult.Failed("最后修改未能保存，作业仍保留在内存中，可重试。");
        }
    }

    /// <summary>宿主放弃本次退出/重启（即使预存已成功）时恢复编辑；真正 Stop/Dispose 后不再解冻。</summary>
    internal void CancelStopPreparation() => CancelStopPreparationCore(null);

    /// <summary>generation 为空取消当前准备；带编号时只允许该编号的旧任务撤销自己，不能解除更新一轮的冻结。</summary>
    private void CancelStopPreparationCore(long? generation)
    {
        bool released = false;
        lock (gate)
        {
            if (disposed || !stopFrozen) return;
            if (generation is { } owner && activeStopGeneration != owner) return;
            stopFrozen = false;
            stopCommitted = false;
            stopPersistedChanges = false;
            activeStopGeneration = 0;
            released = true;
        }

        if (released)
        {
            RaiseOnUiThread(StopPreparationChanged);
        }
    }

    /// <summary>当前是否正在进行切日过渡（会话层状态，UI 据此冻结编辑与导航）。</summary>
    public bool IsTransitioning { get { lock (gate) return transitionInProgress; } }

    public void Dispose()
    {
        CancellationTokenSource? pending;
        BoardExportLease? exporting;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            pending = debounce;
            debounce = null;
            exporting = activeExport;

            // Dispose 只释放运行期资源；最后一次落盘由 PrepareForStopAsync 或显式 Save 完成。
            disposed = true;
            activeStopGeneration = 0;
        }

        // 不在这里 Dispose(pending)：等待方可能还在 Task.Delay 里用它，由它的 finally 负责释放。
        // 停用期间也不再发 UI 通知，免得已拆掉的页面被回调。
        exporting?.Cancel();
        CancelQuietly(pending);
    }

    /// <summary>一次保存的显式快照：日期与代固定，Day/Settings 为深拷贝，不随后续 UI 修改变化。</summary>
    private sealed record SaveSnapshot(DateOnly Date, long Epoch, HomeworkDay Day, BoardSettings Settings, long Revision,
        bool DayDirty, bool SettingsDirty, string DaySignature, long Sequence);

    private readonly record struct SaveOutcome(bool DaySaved, bool SettingsSaved, string? Error, DateTimeOffset? SavedAt,
        string? DayError = null, string? SettingsError = null);

    private sealed record ConfirmStep(bool Committed, string? Error, SaveSnapshot? Snapshot, Task<SaveOutcome>? PendingSettings);
}
