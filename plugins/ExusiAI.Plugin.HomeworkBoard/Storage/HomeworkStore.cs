using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Storage;

/// <summary>读取结果。只有 Missing（确认无主档且无有效备份）与 Valid 允许普通写入。</summary>
public enum HomeworkReadStatus
{
    /// <summary>已确认主档和备份均不存在，可以新建。</summary>
    Missing,
    /// <summary>主档或已安全恢复的主档通过结构和日期/版本校验。</summary>
    Valid,
    /// <summary>权限、占用等 I/O 错误；不能当作缺档，不自动修复或覆盖。</summary>
    TemporarilyUnavailable,
    /// <summary>空内容、无效 JSON 或结构/日期/数值校验失败。</summary>
    Corrupt,
    /// <summary>版本高于本程序支持范围；保留原件，不能降级覆盖。</summary>
    UnsupportedSchema,
}

/// <summary>带明确状态、错误与恢复来源的读取结果。</summary>
public sealed record HomeworkReadResult<T>(
    HomeworkReadStatus Status,
    T? Value,
    string? Error,
    bool FromBackup = false,
    bool Repaired = false,
    string? PreservedOriginalPath = null)
    where T : class
{
    /// <summary>只有有效数据或确认缺档可进入正常写路径。</summary>
    public bool IsWritable => Status is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing;
}

/// <summary>用户明确选择有效副本进行恢复的结果；原件另存路径非空表示它仍保留在磁盘上。</summary>
public sealed record HomeworkExplicitRestoreResult(
    bool Restored,
    string? Error,
    string? PreservedMainPath = null,
    string? PreservedBackupPath = null);

/// <summary>
/// 作业数据的本地存储。每天一个 JSON 文件；写入在实例内串行并走同目录唯一临时文件、
/// 完整写入后落定再替换。损坏主档恢复前保留原件；读取错误不被误判为缺档。
/// </summary>
public sealed class HomeworkStore
{
    /// <summary>一次真实写入冲突的只读快照；DiskText 仅是外部磁盘原文，不是已接受本地草稿，也绝不自动写回。</summary>
    public sealed record ConflictInfo(DateOnly Date, string DiskKind, string DiskText,
        string? PreservedCopyPath, string? PreservationError, long Revision = 0, string Fingerprint = "");

    private sealed record ConflictBaseline(bool Exists, byte[]? Bytes, string Kind, string DiskText,
        string? PreservedCopyPath, string? PreservationError, long Revision)
    {
        public string Fingerprint => Kind + ":" + Convert.ToHexString(SHA256.HashData(Bytes ?? Array.Empty<byte>()));
    }

    /// <summary>确认删除前只读捕获的备份身份；missing/file 才是可授权状态，unsafe 必须保留冲突。</summary>
    internal sealed record ConflictBackupSnapshot(string Kind, string? Fingerprint, string? Error);

    /// <summary>一次只读重载候选：只返回已验证正文、主档/备份身份，不改变任何写保护或持久化记录。</summary>
    internal sealed record ConflictReloadCandidate(HomeworkReadStatus Status, HomeworkDay? Value, bool IsMissing,
        string? Fingerprint, string? Error, ConflictBackupSnapshot? Backup = null);

    /// <summary>归档已原子移出后进程被中断的内存证据；只有同一授权编号可完成幂等交接，绝不再次移动。</summary>
    private sealed record ConfirmedDeletionArchivePending(long Revision, DateOnly Date, string MainFingerprint,
        string BackupFingerprint, string ArchivePath);

    private long conflictRevision;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly string root;

    /// <summary>一个路径的内存持久化记录：内容哈希、长度与 mtime 共同确认文件身份。</summary>
    private sealed record PersistedState(string Json, string Hash, long Length, DateTime LastWriteTimeUtc);

    private readonly Dictionary<string, PersistedState> persisted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> writeBlocked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ConflictBaseline> conflicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ConfirmedDeletionArchivePending> pendingDeletionArchives = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一实例的读/验证/恢复/写入串行，状态缓存和磁盘切换不会彼此穿插。</summary>
    private readonly object operationGate = new();

    public HomeworkStore(string? rootDirectory = null)
    {
        root = string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRoot : rootDirectory;
    }

    public static string DefaultRoot
    {
        get
        {
            // 与宿主 AppPaths 共用同一套覆盖约定：设置后所有数据（含作业本）都落在该根下。
            // 没有这一条，隔离的自动化验收根本跑不起来——作业数据会一直写进用户的真实目录。
            var overridden = Environment.GetEnvironmentVariable("EXUSIAI_DATA_ROOT");
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                return Path.Combine(Path.GetFullPath(overridden), "plugin-data", "homework-board");
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ExusiAI",
                "homework-board");
        }
    }

    public string Root => root;

    public string DaysDirectory => Path.Combine(root, "days");

    /// <summary>明确确认删除时旧 .bak 的无覆盖归档位置；不在 days 或任何自动恢复/清理扫描范围内。</summary>
    public string RecoveryArchiveDirectory => Path.Combine(root, "recovery-archive");

    public string SettingsPath => Path.Combine(root, "settings.json");

    public string DayPath(DateOnly date) => Path.Combine(DaysDirectory, HomeworkDay.Format(date) + ".json");

    /// <summary>因内容未变而跳过的写盘次数（诊断/测试用）。</summary>
    public int SkippedWrites { get; private set; }

    /// <summary>读取失败（文件损坏、IO 错误）的次数；由插件在启动时写日志，避免静默丢数据。</summary>
    public int CorruptReads { get; private set; }

    /// <summary>最近一次读取失败的路径与原因，用于诊断输出。</summary>
    public string? LastCorruption { get; private set; }

    /// <summary>最近一次用 .bak 修复主文件的路径。</summary>
    public string? LastRepair { get; private set; }

    /// <summary>本次进程内用 .bak 修复主文件的次数。</summary>
    public int Repairs { get; private set; }

    /// <summary>本次进程内由用户明确选择有效文件完成恢复的次数。</summary>
    public int ExplicitRestores { get; private set; }

    /// <summary>最近一次保留期清理的摘要（只含计数与跳过原因，不含任何作业正文）。</summary>
    public string LastPruneSummary { get; private set; } = "prune: not-run";

    /// <summary>仅测试注入：在真正落盘前阻塞线程，模拟慢盘；不改变生产调用路径。</summary>
    internal Action<string>? BeforeWriteForTests { get; set; }

    /// <summary>仅测试注入：在待清理路径重新探测与身份复核之前调用；初步身份核对后、取得最终锁定句柄前另由BeforePruneFinalDeleteForTests观察。</summary>
    internal Action<string>? BeforePruneDeleteForTests { get; set; }

    // 仅测试：在初步身份核对之后、最终锁定句柄哈希/删除之前观察；保留r65/r67替换草稿场景。
    internal Action<string>? BeforePruneFinalDeleteForTests { get; set; }
    /// <summary>仅测试注入：最终身份已确认且删除权限已锁定后、提交删除前调用；此处真实外部写入/删除尝试应被同一句柄拒绝。</summary>
    internal Action<string>? DuringPruneLockedCommitForTests { get; set; }

    /// <summary>仅测试：正式替换/落定成功并推进内存身份后、回读校验前调用，可注入回读暂时失败。</summary>
    internal Action<string>? AfterPublishBeforeVerifyForTests { get; set; }

    /// <summary>仅测试：显式恢复候选落定后、回读校验前调用；用于触发真实回滚并观察候选删除边界。</summary>
    internal Action<string>? AfterExplicitRestorePublishForTests { get; set; }

    /// <summary>仅测试：回滚已核对当前仍是候选、按路径删除前调用；此阶段若出现外部第三版本，绝不能被删除。</summary>
    internal Action<string>? BeforeExplicitRestoreRollbackDeleteForTests { get; set; }

    /// <summary>最近一次因外部修改冲突而保留的现场副本路径；只用于诊断与测试，不记录正文。</summary>
    public string? LastConflictPath { get; private set; }
    public string? LastConflictError { get; private set; }

    /// <summary>最近一次确认删除归档的完整路径；没有备份时为 null。供界面如实说明旧备份去向。</summary>
    public string? LastArchivedBackupPath { get; private set; }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> RootGates =
        new(StringComparer.OrdinalIgnoreCase);

    private object RootGate
    {
        get
        {
            var key = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return RootGates.GetOrAdd(key, _ => new object());
        }
    }

    /// <summary>读取设置。主档不可读时区分占用、损坏和不支持版本；绝不把失败伪装成可写默认值。</summary>
    public HomeworkReadResult<BoardSettings> ReadSettings()
    {
        lock (operationGate)
        {
            var result = ReadOrRecover<BoardSettings>(SettingsPath, ValidateSettings);
            if (result.Status == HomeworkReadStatus.Valid && result.Value is { } settings)
            {
                settings.Normalize();
                return result with { Value = settings };
            }

            return result;
        }
    }

    /// <summary>兼容旧调用方；读取失败返回不可写的空设置占位，磁盘原件由写保护保留，界面应使用 ReadSettings 的真实状态。</summary>
    public BoardSettings LoadSettings()
    {
        var result = ReadSettings();
        if (result.Value is { } settings)
        {
            return settings;
        }

        var fallback = new BoardSettings();
        fallback.Normalize();
        return fallback;
    }

    /// <summary>
    /// 仅在设置主档与备份都已确认损坏/缺失且没有可自动采用的备份时，才接受用户明确挑选的有效 JSON 副本。
    /// 不绕过暂不可用、不支持版本或可自动恢复的备份；成功的恢复保留全部损坏原件并建立新的持久化身份。
    /// </summary>
    public HomeworkExplicitRestoreResult TryRestoreSettingsFromFile(string sourcePath) =>
        TryRestoreFromExplicitSource<BoardSettings>(SettingsPath, sourcePath, ValidateSettings, "设置");

    public bool TrySaveSettings(BoardSettings settings, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (operationGate)
        {
            settings.Normalize();
            var verdict = ValidateSettings(settings);
            if (verdict.Status != HomeworkReadStatus.Valid)
            {
                error = verdict.Error ?? "设置结构无效，未写入。";
                return false;
            }

            return TryWrite(SettingsPath, settings, out error);
        }
    }

    /// <summary>
    /// 仅规范化内存展示模型：空白班名沿用当前设置，启用科目按既有顺序补齐。只供已完成只读校验的新对象使用；
    /// 不写盘、不改磁盘指纹、不改变已有富文本，常规加载与冲突重载共用，避免同一天因入口不同呈现不同。
    /// </summary>
    internal static void NormalizeLoadedDay(HomeworkDay day, BoardSettings settings)
    {
        if (string.IsNullOrWhiteSpace(day.ClassName)) day.ClassName = settings.ClassName;
        day.EnsureEntries(settings.VisibleSubjects);
    }

    /// <summary>读取指定日期。日期与版本、结构、数值统一验证后再归一，失败结果不可写。</summary>
    public HomeworkReadResult<HomeworkDay> ReadDay(DateOnly date, BoardSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (operationGate)
        {
            var result = ReadOrRecover<HomeworkDay>(DayPath(date), value => ValidateDay(value, date));
            if (result.Status == HomeworkReadStatus.Valid && result.Value is { } day)
            {
                // 校验已经确认 date 就是预期日期、entries/runs 无空元素且无重复。
                NormalizeLoadedDay(day, settings);
                return result with { Value = day };
            }

            if (result.Status == HomeworkReadStatus.Missing)
            {
                return result with
                {
                    Value = HomeworkDay.Create(date, settings.ClassName, settings.VisibleSubjects, settings.Template)
                };
            }

            return result;
        }
    }

    /// <summary>兼容旧调用方。读取失败时返回的占位不可写（store 已阻断），不能据此覆盖原件。</summary>
    public HomeworkDay LoadDay(DateOnly date, BoardSettings settings) =>
        ReadDay(date, settings).Value ?? HomeworkDay.Create(date, settings.ClassName, settings.VisibleSubjects, settings.Template);

    /// <summary>仅在指定日期主档与备份均不可用时，由用户显式选择同日的有效备份/导出来源恢复；不代替正常自动恢复。</summary>
    public HomeworkExplicitRestoreResult TryRestoreDayFromFile(DateOnly date, string sourcePath) =>
        TryRestoreFromExplicitSource<HomeworkDay>(DayPath(date), sourcePath, value => ValidateDay(value, date), "当天作业");

    public bool TrySaveDay(HomeworkDay day, out string? error)
    {
        ArgumentNullException.ThrowIfNull(day);
        lock (operationGate)
        {
            error = null;
            if (HomeworkDay.Parse(day.Date) is not { } date)
            {
                error = "日期格式无效：" + day.Date;
                return false;
            }

            var verdict = ValidateDay(day, date);
            if (verdict.Status != HomeworkReadStatus.Valid)
            {
                error = verdict.Error ?? "作业结构无效，未写入。";
                return false;
            }

            if (writeBlocked.TryGetValue(DayPath(date), out var blocked))
            {
                error = blocked;
                return false;
            }

            // 先对未改时间的快照验证“就是上次已写内容”，以免每次更新 UpdatedAt 后永远无法跳过。
            string json;
            try
            {
                json = JsonSerializer.Serialize(day, JsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                error = ex.Message;
                return false;
            }

            var unchanged = CheckPersistedState(DayPath(date), json, out error);
            if (unchanged == PersistedCheck.Same)
            {
                SkippedWrites++;
                return true;
            }
            if (unchanged == PersistedCheck.Failed) return false;

            day.UpdatedAt = DateTimeOffset.Now;
            try { json = JsonSerializer.Serialize(day, JsonOptions); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                error = ex.Message;
                return false;
            }

            return TryWritePrepared(DayPath(date), json, out error);
        }
    }

    /// <summary>
    /// 清理超过保留期的每日档，返回删除的主档数量。宁可保留也不误删：只读保护/冲突记录、当前已加载日期、
    /// 读取失败或结构/版本无效的档案一律跳过；主档未被确认删除前不删除其备份；启动读取失败处于写保护时整体不清理。
    /// </summary>
    public int Prune(int keepDays = 180, DateOnly? protectedDate = null)
    {
        if (keepDays < 1)
        {
            keepDays = 180;
        }

        var cutoff = DateOnly.FromDateTime(DateTime.Today).AddDays(-keepDays);
        var removed = 0;
        var examined = 0;
        var backupsRemoved = 0;
        var skippedCurrent = 0;
        var skippedProtected = 0;
        var skippedInvalid = 0;
        var skippedLocked = 0;
        var skippedBackup = 0;
        lock (operationGate)
        {
            if (writeBlocked.Count > 0)
            {
                LastPruneSummary = "prune: skipped (read-protection-active=" + writeBlocked.Count + ")";
                return 0;
            }

            try
            {
                if (!Directory.Exists(DaysDirectory))
                {
                    LastPruneSummary = "prune: simulated-empty";
                    return 0;
                }

                // days 本身是 junction/符号链接时，枚举会把关联目录里的普通文件误当成本业务自有档。
                // 不跟随、不枚举、不删除任何一项；也不声称能借此获得跨实例目录所有权。
                if ((File.GetAttributes(DaysDirectory) & FileAttributes.ReparsePoint) != 0)
                {
                    LastPruneSummary = "prune: skipped (days-reparse-root)";
                    return 0;
                }

                foreach (var file in Directory.EnumerateFiles(DaysDirectory, "*.json"))
                {
                    var parsed = HomeworkDay.Parse(Path.GetFileNameWithoutExtension(file));
                    if (parsed is null || parsed >= cutoff)
                    {
                        continue;
                    }

                    examined++;
                    if (protectedDate.HasValue && parsed == protectedDate.Value)
                    {
                        skippedCurrent++;
                        continue;
                    }
                    if (writeBlocked.ContainsKey(file))
                    {
                        skippedProtected++;
                        continue;
                    }

                    // 只读探测：坏档、未来版本、暂不可读（占用/权限）都保留现场，绝不在清理阶段顺手删除或“修复”。
                    var probe = Probe<HomeworkDay>(file, value => ValidateDay(value, parsed.Value));
                    if (probe.Status != HomeworkReadStatus.Valid)
                    {
                        skippedInvalid++;
                        continue;
                    }

                    var backup = file + ".bak";
                    string mainIdentity;
                    string? backupIdentity = null;
                    bool hasBackup;
                    try
                    {
                        mainIdentity = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
                        hasBackup = File.Exists(backup) || Directory.Exists(backup);
                        if (hasBackup)
                        {
                            if (Directory.Exists(backup))
                            {
                                // 身份不明/异常备份路径：整对保留，不能删掉唯一可对照的主档后留下未知目标。
                                skippedBackup++;
                                continue;
                            }
                            var backupProbe = Probe<HomeworkDay>(backup, value => ValidateDay(value, parsed.Value));
                            if (backupProbe.Status != HomeworkReadStatus.Valid)
                            {
                                // 未来版本、损坏、占用/权限不足或日期身份不符的备份可能比主档更珍贵，整对保留。
                                skippedInvalid++;
                                continue;
                            }
                            backupIdentity = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(backup)));
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        skippedLocked++;
                        continue;
                    }

                    // 删除前再次只读校验主档仍是同一份有效内容；上次探测到实际删除之间发生外部更改即整对保留。
                    BeforePruneDeleteForTests?.Invoke(file);
                    var recheck = Probe<HomeworkDay>(file, value => ValidateDay(value, parsed.Value));
                    if (recheck.Status != HomeworkReadStatus.Valid) { skippedInvalid++; continue; }
                    try
                    {
                        if (!string.Equals(mainIdentity, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), StringComparison.Ordinal))
                        { skippedInvalid++; continue; }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { skippedLocked++; continue; }
                    var finalMain = TryDeleteIfUnchanged(file, mainIdentity, BeforePruneFinalDeleteForTests, DuringPruneLockedCommitForTests);
                    if (finalMain != PruneDeleteOutcome.Deleted)
                    {
                        // 主档身份变化/锁定/删除失败：其 .bak 可能仍是唯一可用副本，绝不能在此时尝试删除备份。
                        if (finalMain == PruneDeleteOutcome.Changed) skippedInvalid++;
                        else skippedLocked++;
                        continue;
                    }

                    removed++;
                    if (backupIdentity is not null)
                    {
                        // 主档已删后，备份删除前仍须复核：不支持/坏/锁/身份变化都只保留备份，不能盲目跟随删除。
                        if (!File.Exists(backup)) { skippedBackup++; }
                        else
                        {
                            BeforePruneDeleteForTests?.Invoke(backup);
                            var backupRecheck = Probe<HomeworkDay>(backup, value => ValidateDay(value, parsed.Value));
                            string? currentBackup = null;
                            try { currentBackup = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(backup))); }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                            if (backupRecheck.Status != HomeworkReadStatus.Valid || !string.Equals(backupIdentity, currentBackup, StringComparison.Ordinal))
                                skippedBackup++;
                            else if (TryDeleteIfUnchanged(backup, backupIdentity, BeforePruneFinalDeleteForTests, DuringPruneLockedCommitForTests) == PruneDeleteOutcome.Deleted)
                                backupsRemoved++;
                            else skippedBackup++;
                        }
                    }
                }
            }
            catch (IOException)
            {
                // 枚举中断：已完成的删除计数保留，摘要说明异常；不影响使用。
            }
            catch (UnauthorizedAccessException)
            {
            }

            LastPruneSummary = "prune: examined=" + examined + ", removed=" + removed + ", backupsRemoved=" + backupsRemoved
                + ", skippedCurrent=" + skippedCurrent + ", skippedProtected=" + skippedProtected
                + ", skippedInvalid=" + skippedInvalid + ", skippedLocked=" + skippedLocked + ", skippedBackup=" + skippedBackup;
            return removed;
        }
    }

    /// <summary>
    /// 枚举 days 目录下合法的历史留档日期（按日期倒序）。只认 yyyy-MM-dd.json 文件名，
    /// .bak 与杂文件忽略；目录不存在或枚举失败时返回已收集的部分，不抛异常、不写盘。
    /// </summary>
    public IReadOnlyList<DateOnly> ListArchivedDays()
    {
        var dates = new List<DateOnly>();
        try
        {
            if (!Directory.Exists(DaysDirectory))
            {
                return dates;
            }

            foreach (var file in Directory.EnumerateFiles(DaysDirectory, "*.json"))
            {
                if (HomeworkDay.Parse(Path.GetFileNameWithoutExtension(file)) is { } date)
                {
                    dates.Add(date);
                }
            }
        }
        catch (IOException)
        {
            // 枚举中途失败：返回已经收集到的部分。
        }
        catch (UnauthorizedAccessException)
        {
        }

        dates.Sort((left, right) => right.CompareTo(left));
        return dates;
    }

    /// <summary>
    /// 读取某天历史留档的只读摘要（已填科目数 + 首条非空作业的预览）。
    /// 与 LoadDay 不同：不回退 .bak、不修复、不写盘，读不出来就返回 null。
    /// </summary>
    public ArchivedDaySummary? ReadArchivedSummary(DateOnly date)
    {
        try
        {
            var path = DayPath(date);
            if (!File.Exists(path))
            {
                return null;
            }

            var day = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(path), JsonOptions);
            if (day?.Entries is null)
            {
                return null;
            }

            var filled = 0;
            var preview = string.Empty;
            foreach (var entry in day.Entries)
            {
                // 结构损坏（Entries/Runs 为 null、数组里有 null 元素）的档案按不可读处理，
                // 不能让它把整个历史留档浮层炸掉。
                if (entry?.Runs is null || entry.Runs.Any(run => run is null || run.Text is null))
                {
                    return null;
                }

                var text = entry.PlainText;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                filled++;
                if (preview.Length == 0)
                {
                    preview = CollapsePreview(text);
                }
            }

            return new ArchivedDaySummary(date, filled, preview);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 只读读取某天存档的全部内容，供历史浮层展开查看。
    /// 与 <see cref="LoadDay"/> 不同：不回退 .bak、不修复、不写盘、也不改 CorruptReads/LastCorruption；
    /// 读不出来时返回 null 并给出原因，由调用方明确显示“读取失败”，不能伪装成空记录或已恢复。
    /// </summary>
    public HomeworkDay? ReadArchivedDay(DateOnly date, out string? error)
    {
        error = null;
        try
        {
            var path = DayPath(date);
            if (!File.Exists(path))
            {
                error = "存档文件不存在。";
                return null;
            }

            var day = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(path), JsonOptions);
            if (day?.Entries is null)
            {
                error = "存档内容无法解析（缺少作业条目）。";
                return null;
            }

            foreach (var entry in day.Entries)
            {
                if (entry?.Runs is null || entry.Runs.Any(run => run is null || run.Text is null))
                {
                    error = "存档结构损坏（作业条目或文本段缺失）。";
                    return null;
                }
            }

            return day;
        }
        catch (IOException exception)
        {
            error = exception.Message;
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            error = exception.Message;
            return null;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return null;
        }
        catch (NotSupportedException exception)
        {
            error = exception.Message;
            return null;
        }
    }

    /// <summary>把多行、连续空白的作业文字压成一行短预览（最多 24 字）。</summary>
    private static string CollapsePreview(string text)
    {
        var builder = new System.Text.StringBuilder(32);
        var pendingSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && builder.Length > 0)
            {
                builder.Append(' ');
            }

            pendingSpace = false;
            builder.Append(ch);
            if (builder.Length >= 24)
            {
                break;
            }
        }

        return builder.ToString();
    }

    /// <summary>「导出图片」的落盘位置：数据根下的 exports\export-yyyy-MM-dd.png。</summary>
    public string ExportPath(DateOnly date) =>
        Path.Combine(root, "exports", "export-" + HomeworkDay.Format(date) + ".png");

    private enum PruneDeleteOutcome { Deleted, Changed, Unavailable }

    // B5历史清理与显式恢复回滚共用：初步身份验证后，最终在同一个打开句柄上核对内容并提交删除，禁止按路径删掉被替换的新文件。
    // Windows句柄只共享READ：既有/后续写入、重命名、删除请求都会共享冲突；FileDispositionInfo针对同一文件对象，关闭后生效。
    // 不支持的平台保留旧校验/路径删除回退，它仍有最后核对到删除的窗口，不宣称跨平台原子。
    private static PruneDeleteOutcome TryDeleteIfUnchanged(string path, string expectedIdentity, Action<string>? beforeFinalCheckForTests, Action<string>? duringLockedCommitForTests)
    {
        try
        {
            if (!File.Exists(path)) return PruneDeleteOutcome.Unavailable;
            if (!string.Equals(expectedIdentity, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), StringComparison.Ordinal))
                return PruneDeleteOutcome.Changed;
            beforeFinalCheckForTests?.Invoke(path);
            if (!File.Exists(path)) return PruneDeleteOutcome.Unavailable;
            if (OperatingSystem.IsWindows())
                return TryDeleteIfUnchangedOnWindows(path, expectedIdentity, duringLockedCommitForTests);
            if (!string.Equals(expectedIdentity, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), StringComparison.Ordinal))
                return PruneDeleteOutcome.Changed;
            duringLockedCommitForTests?.Invoke(path);
            return TryDelete(path) ? PruneDeleteOutcome.Deleted : PruneDeleteOutcome.Unavailable;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return PruneDeleteOutcome.Unavailable;
        }
    }

    private const uint WinDeleteAccess = 0x00010000;
    private const uint WinGenericRead = 0x80000000;
    private const uint WinShareRead = 0x00000001;
    private const uint WinOpenExisting = 3;
    private const uint WinAttributeNormal = 0x00000080;
    private const int WinFileDispositionInfo = 4;
    private const uint WinOpenReparsePoint = 0x00200000;
    private const int WinFileAttributeTagInfoClass = 9;
    private const uint WinAttributeReparsePoint = 0x00000400;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinFileDispositionInfoData
    {
        // Win32 BOOLEAN是1字节；必须按U1封送，不能按默认4字节bool传递。
        public byte DeleteFile;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinFileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int informationClass,
        ref WinFileDispositionInfoData information, uint bufferSize);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int informationClass,
        out WinFileAttributeTagInfo information, uint bufferSize);

    private static PruneDeleteOutcome TryDeleteIfUnchangedOnWindows(string path, string expectedIdentity, Action<string>? duringLockedCommitForTests)
    {
        // 打开目录项本身，避免 CreateFileW 跟随符号链接后把包外同哈希目标作为删除对象。
        using var handle = CreateFileW(path, WinGenericRead | WinDeleteAccess, WinShareRead, IntPtr.Zero, WinOpenExisting, WinAttributeNormal | WinOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return PruneDeleteOutcome.Unavailable;
        if (!GetFileInformationByHandleEx(handle, WinFileAttributeTagInfoClass, out var tag, (uint)System.Runtime.InteropServices.Marshal.SizeOf<WinFileAttributeTagInfo>()))
            return PruneDeleteOutcome.Unavailable;
        if ((tag.FileAttributes & WinAttributeReparsePoint) != 0) return PruneDeleteOutcome.Changed;
        using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        var identity = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(expectedIdentity, identity, StringComparison.Ordinal)) return PruneDeleteOutcome.Changed;
        duringLockedCommitForTests?.Invoke(path);
        var disposition = new WinFileDispositionInfoData { DeleteFile = 1 };
        var size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WinFileDispositionInfoData>();
        if (!SetFileInformationByHandle(stream.SafeFileHandle, WinFileDispositionInfo, ref disposition, size))
            return PruneDeleteOutcome.Unavailable;
        // 标记的是已锁定的同一文件对象；finally关闭最后一个句柄后目录项才实际删除，即使仍有已共享删除的只读观察者。
        return PruneDeleteOutcome.Deleted;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private enum PersistedCheck { Different, Same, Failed }

    private sealed record Candidate<T>(
        HomeworkReadStatus Status,
        T? Value,
        string? Json,
        string? RawHash,
        long RawLength,
        string? Error) where T : class;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static (HomeworkReadStatus Status, string? Error) ValidateSchema(int schemaVersion) =>
        schemaVersion == HomeworkDay.CurrentSchemaVersion
            ? (HomeworkReadStatus.Valid, null)
            : schemaVersion > HomeworkDay.CurrentSchemaVersion
                ? (HomeworkReadStatus.UnsupportedSchema, $"文件版本 {schemaVersion} 高于当前支持的版本 {HomeworkDay.CurrentSchemaVersion}。")
                : (HomeworkReadStatus.Corrupt, $"文件版本 {schemaVersion} 无效。");

    private static (HomeworkReadStatus Status, string? Error) ValidateDay(HomeworkDay? day, DateOnly expectedDate)
    {
        if (day is null) return (HomeworkReadStatus.Corrupt, "作业数据为空。");
        var schema = ValidateSchema(day.SchemaVersion);
        if (schema.Status != HomeworkReadStatus.Valid) return schema;
        if (HomeworkDay.Parse(day.Date) is not { } actualDate)
            return (HomeworkReadStatus.Corrupt, "作业日期字段无效。");
        if (actualDate != expectedDate)
            return (HomeworkReadStatus.Corrupt, "作业文件内日期与文件名不一致。");
        if (day.Entries is null) return (HomeworkReadStatus.Corrupt, "作业条目列表缺失。");
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in day.Entries)
        {
            if (entry is null) return (HomeworkReadStatus.Corrupt, "作业条目包含空元素。");
            if (string.IsNullOrWhiteSpace(entry.SubjectId)) return (HomeworkReadStatus.Corrupt, "作业条目缺少科目键。");
            if (!subjects.Add(entry.SubjectId)) return (HomeworkReadStatus.Corrupt, "作业条目包含重复科目键：" + entry.SubjectId);
            if (entry.Runs is null) return (HomeworkReadStatus.Corrupt, "作业条目的文本段列表缺失。");
            foreach (var run in entry.Runs)
            {
                if (run is null) return (HomeworkReadStatus.Corrupt, "作业文本段包含空元素。");
                if (run.Text is null) return (HomeworkReadStatus.Corrupt, "作业文本段的文本为空值。");
                if (!double.IsFinite(run.Scale) || run.Scale <= 0) return (HomeworkReadStatus.Corrupt, "作业文本段字号倍率无效。");
            }
        }

        return (HomeworkReadStatus.Valid, null);
    }

    private static (HomeworkReadStatus Status, string? Error) ValidateSettings(BoardSettings? settings)
    {
        if (settings is null) return (HomeworkReadStatus.Corrupt, "设置数据为空。");
        var schema = ValidateSchema(settings.SchemaVersion);
        if (schema.Status != HomeworkReadStatus.Valid) return schema;
        if (settings.EnabledSubjects is null) return (HomeworkReadStatus.Corrupt, "启用科目列表缺失。");
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in settings.EnabledSubjects)
        {
            if (string.IsNullOrWhiteSpace(id)) return (HomeworkReadStatus.Corrupt, "启用科目列表包含空值。");
            if (!enabled.Add(id)) return (HomeworkReadStatus.Corrupt, "启用科目列表包含重复项。");
        }
        if (settings.SubjectNames is null || settings.CustomSubjects is null)
            return (HomeworkReadStatus.Corrupt, "科目设置结构缺失。");
        foreach (var pair in settings.SubjectNames)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                return (HomeworkReadStatus.Corrupt, "科目改名设置包含空值。");
        }
        var customIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var custom in settings.CustomSubjects)
        {
            if (custom is null) return (HomeworkReadStatus.Corrupt, "自定义科目包含空元素。");
            if (string.IsNullOrWhiteSpace(custom.Id) || string.IsNullOrWhiteSpace(custom.Name))
                return (HomeworkReadStatus.Corrupt, "自定义科目包含空键或空名称。");
            if (!customIds.Add(custom.Id)) return (HomeworkReadStatus.Corrupt, "自定义科目包含重复键：" + custom.Id);
        }
        if (!double.IsFinite(settings.FontScale)) return (HomeworkReadStatus.Corrupt, "字号倍率不是有限数值。");
        return (HomeworkReadStatus.Valid, null);
    }

    private Candidate<T> Probe<T>(string path, Func<T, (HomeworkReadStatus Status, string? Error)> validate)
        where T : class
    {
        try
        {
            var raw = File.ReadAllBytes(path);
            var rawHash = Convert.ToHexString(SHA256.HashData(raw));
            if (raw.Length == 0) return CandidateFailure<T>(path, HomeworkReadStatus.Corrupt, "文件为空。", rawHash, raw.Length);
            var span = raw.AsSpan();
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span[3..];
            string json;
            try { json = StrictUtf8.GetString(span); }
            catch (DecoderFallbackException) { return CandidateFailure<T>(path, HomeworkReadStatus.Corrupt, "文件不是有效 UTF-8。", rawHash, raw.Length); }
            if (string.IsNullOrWhiteSpace(json)) return CandidateFailure<T>(path, HomeworkReadStatus.Corrupt, "文件为空。", rawHash, raw.Length);
            T? value;
            try { value = JsonSerializer.Deserialize<T>(json, JsonOptions); }
            catch (JsonException exception) { return CandidateFailure<T>(path, HomeworkReadStatus.Corrupt, exception.Message, rawHash, raw.Length); }
            catch (NotSupportedException exception) { return CandidateFailure<T>(path, HomeworkReadStatus.Corrupt, exception.Message, rawHash, raw.Length); }
            if (value is null) return CandidateFailure<T>(path, HomeworkReadStatus.Corrupt, "文件内容为 null。", rawHash, raw.Length);
            var verdict = validate(value);
            if (verdict.Status != HomeworkReadStatus.Valid)
                return CandidateFailure<T>(path, verdict.Status, verdict.Error ?? "结构校验失败。", rawHash, raw.Length);
            return new Candidate<T>(HomeworkReadStatus.Valid, value, json, rawHash, raw.Length, null);
        }
        catch (FileNotFoundException)
        {
            return new Candidate<T>(HomeworkReadStatus.Missing, null, null, null, 0, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new Candidate<T>(HomeworkReadStatus.Missing, null, null, null, 0, null);
        }
        catch (UnauthorizedAccessException exception)
        {
            return CandidateFailure<T>(path, HomeworkReadStatus.TemporarilyUnavailable, exception.Message, null, 0);
        }
        catch (IOException exception)
        {
            return CandidateFailure<T>(path, HomeworkReadStatus.TemporarilyUnavailable, exception.Message, null, 0);
        }
    }

    private Candidate<T> CandidateFailure<T>(string path, HomeworkReadStatus status, string error, string? rawHash, long rawLength)
        where T : class
    {
        RecordCorruption(path, error);
        return new Candidate<T>(status, null, null, rawHash, rawLength, error);
    }

    /// <summary>读主档/备份并统一验证。占用不尝试恢复；损坏且备份有效才保留原件后原子恢复。</summary>
    private HomeworkReadResult<T> ReadOrRecover<T>(string path, Func<T, (HomeworkReadStatus Status, string? Error)> validator)
        where T : class
    {
        lock (operationGate)
        {
            var main = Probe(path, validator);
            if (main.Status == HomeworkReadStatus.Valid)
            {
                Remember(path, main);
                return new HomeworkReadResult<T>(HomeworkReadStatus.Valid, main.Value, null);
            }

            if (main.Status is HomeworkReadStatus.TemporarilyUnavailable or HomeworkReadStatus.UnsupportedSchema)
            {
                BlockWrites(path, main.Status == HomeworkReadStatus.UnsupportedSchema
                    ? "数据文件版本高于当前程序支持范围，已禁止写入以保留原件。"
                    : "数据文件当前读不出来（可能已被占用或权限不足），已禁止写入以免覆盖原件。");
                return new HomeworkReadResult<T>(main.Status, null, main.Error);
            }

            var backup = Probe(path + ".bak", validator);
            if (backup.Status == HomeworkReadStatus.Valid)
            {
                if (TryRestoreFromValidatedBackup(path, main, backup, out var preserved, out var recoveryError))
                {
                    return new HomeworkReadResult<T>(HomeworkReadStatus.Valid, backup.Value, null, true, true, preserved);
                }

                BlockWrites(path, "备份恢复未安全完成，已保持写保护；原件与备份均保留，可稍后重试。");
                return new HomeworkReadResult<T>(HomeworkReadStatus.TemporarilyUnavailable, null, recoveryError, true, false, preserved);
            }

            if (main.Status == HomeworkReadStatus.Missing && backup.Status == HomeworkReadStatus.Missing)
            {
                lock (operationGate)
                {
                    persisted.Remove(path);
                    writeBlocked.Remove(path);
                }
                return new HomeworkReadResult<T>(HomeworkReadStatus.Missing, null, null);
            }

            if (backup.Status == HomeworkReadStatus.TemporarilyUnavailable)
            {
                BlockWrites(path, "主档不可用且备份暂时无法读取，已禁止写入以保留所有副本。");
                return new HomeworkReadResult<T>(HomeworkReadStatus.TemporarilyUnavailable, null, backup.Error);
            }
            if (backup.Status == HomeworkReadStatus.UnsupportedSchema)
            {
                BlockWrites(path, "备份版本高于当前程序支持范围，已禁止写入以保留原件。");
                return new HomeworkReadResult<T>(HomeworkReadStatus.UnsupportedSchema, null, backup.Error);
            }

            BlockWrites(path, "数据文件无法读取，且没有通过校验的备份；已禁止普通写入，需显式恢复或另存。");
            return new HomeworkReadResult<T>(HomeworkReadStatus.Corrupt, null, main.Error ?? backup.Error ?? "数据内容损坏。");
        }
    }

    private static string HashOf(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw));

    /// <summary>诊断只留最近失败的文件与原因，不写入用户正文。</summary>
    private void RecordCorruption(string path, string reason)
    {
        CorruptReads++;
        LastCorruption = path + ": " + reason;
    }

    private void Remember<T>(string path, Candidate<T> valid) where T : class
    {
        try
        {
            persisted[path] = new PersistedState(valid.Json!, valid.RawHash!, valid.RawLength, File.GetLastWriteTimeUtc(path));
            writeBlocked.Remove(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            persisted.Remove(path);
        }
    }

    /// <summary>
    /// 显式恢复的受控事务：只接受确已损坏/缺失且没有有效备份的主档；先验证用户选的有效副本并写妥唯一临时文件，
    /// 再比较字节、把所有损坏原件移到不可覆盖的 quarantine，最后落定并回读新主档。任何一步失败都阻止普通写入并尽量放回原件。
    /// </summary>
    private HomeworkExplicitRestoreResult TryRestoreFromExplicitSource<T>(string path, string sourcePath,
        Func<T, (HomeworkReadStatus Status, string? Error)> validator, string label) where T : class
    {
        lock (operationGate)
        {
            string? temp = null;
            string? mainQuarantine = null;
            string? backupQuarantine = null;
            string? candidateHash = null;
            long candidateLength = 0;
            var mainMoved = false;
            var backupMoved = false;
            var placed = false;
            var backupPath = path + ".bak";
            try
            {
                var main = Probe(path, validator);
                var backup = Probe(backupPath, validator);
                if (main.Status == HomeworkReadStatus.Valid || backup.Status == HomeworkReadStatus.Valid)
                    return new HomeworkExplicitRestoreResult(false, "当前仍有通过校验的文件，应先重新读取或按备份恢复流程处理，不进入显式覆盖。");
                if (main.Status is HomeworkReadStatus.TemporarilyUnavailable or HomeworkReadStatus.UnsupportedSchema
                    || backup.Status is HomeworkReadStatus.TemporarilyUnavailable or HomeworkReadStatus.UnsupportedSchema)
                    return new HomeworkExplicitRestoreResult(false, "当前仍有没有成功读取的文件（占用、权限或更高版本）；不能确认它是否有效，未作任何更改，请解决后重新读取。");
                if (main.Status == HomeworkReadStatus.Missing && backup.Status == HomeworkReadStatus.Missing)
                    return new HomeworkExplicitRestoreResult(false, "主档与备份都不存在，不需要显式恢复。");
                if (main.Status is not (HomeworkReadStatus.Corrupt or HomeworkReadStatus.Missing)
                    || backup.Status is not (HomeworkReadStatus.Corrupt or HomeworkReadStatus.Missing))
                    return new HomeworkExplicitRestoreResult(false, "当前状态不适合显式恢复，未作任何更改。");
                if (string.IsNullOrWhiteSpace(sourcePath))
                    return new HomeworkExplicitRestoreResult(false, "未选择用于恢复的有效文件。");
                string resolvedSource;
                try { resolvedSource = Path.GetFullPath(sourcePath); }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
                { return new HomeworkExplicitRestoreResult(false, "所选文件路径无效：" + exception.Message); }

                var source = Probe(resolvedSource, validator);
                if (source.Status != HomeworkReadStatus.Valid || source.Json is null)
                    return new HomeworkExplicitRestoreResult(false, "所选文件不是有效的" + label + "数据：" + (source.Error ?? "无法读取或类型不匹配") + " 未作任何更改。");

                // 先准备落定且可回读的候选；原件此时尚未移动。
                temp = WriteDurableTemp(path, source.Json);
                var candidateBytes = Utf8NoBom.GetBytes(source.Json);
                candidateHash = HashOf(candidateBytes);
                candidateLength = candidateBytes.LongLength;
                var token = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8];

                if (File.Exists(path))
                {
                    if (main.Status != HomeworkReadStatus.Corrupt || main.RawHash is null)
                        throw new IOException("主档状态在恢复期间发生变化，请重新读取后再试。");
                    var currentMain = File.ReadAllBytes(path);
                    if (currentMain.LongLength != main.RawLength || !string.Equals(HashOf(currentMain), main.RawHash, StringComparison.Ordinal))
                        throw new IOException("主档在恢复前已被其他任务更新，未覆盖该文件。");
                    mainQuarantine = path + ".explicit-recovery-" + token + ".bad";
                    File.Move(path, mainQuarantine, overwrite: false);
                    mainMoved = true;
                }
                else if (main.Status == HomeworkReadStatus.Corrupt)
                {
                    throw new IOException("主档在恢复前被其他任务移除，请重新读取。");
                }

                if (File.Exists(backupPath))
                {
                    if (backup.Status != HomeworkReadStatus.Corrupt || backup.RawHash is null)
                        throw new IOException("备份状态在恢复期间发生变化，请重新读取后再试。");
                    var currentBackup = File.ReadAllBytes(backupPath);
                    if (currentBackup.LongLength != backup.RawLength || !string.Equals(HashOf(currentBackup), backup.RawHash, StringComparison.Ordinal))
                        throw new IOException("备份在恢复前已被其他任务更新，未覆盖该文件。");
                    backupQuarantine = backupPath + ".explicit-recovery-" + token + ".bad";
                    File.Move(backupPath, backupQuarantine, overwrite: false);
                    backupMoved = true;
                }
                else if (backup.Status == HomeworkReadStatus.Corrupt)
                {
                    throw new IOException("备份在恢复前被其他任务移除，请重新读取。");
                }

                File.Move(temp, path, overwrite: false);
                temp = null;
                placed = true;
                AfterExplicitRestorePublishForTests?.Invoke(path);
                var written = File.ReadAllBytes(path);
                if (written.LongLength != candidateLength || !string.Equals(HashOf(written), candidateHash, StringComparison.Ordinal))
                    throw new IOException("显式恢复后回读校验不一致。");
                persisted[path] = new PersistedState(source.Json, candidateHash, written.LongLength, File.GetLastWriteTimeUtc(path));
                writeBlocked.Remove(path);
                ExplicitRestores++;
                return new HomeworkExplicitRestoreResult(true, null, mainMoved ? mainQuarantine : null, backupMoved ? backupQuarantine : null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                var detail = exception.Message;
                // 只有确认路径上仍是本次的候选时才撤回它；原件或他人的新文件绝不覆盖。
                if (placed && candidateHash is not null)
                {
                    try
                    {
                        var current = File.ReadAllBytes(path);
                        if (current.LongLength == candidateLength && string.Equals(HashOf(current), candidateHash, StringComparison.Ordinal))
                            _ = TryDeleteIfUnchanged(path, candidateHash, BeforeExplicitRestoreRollbackDeleteForTests, duringLockedCommitForTests: null);
                    }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { }
                }
                if (mainMoved && mainQuarantine is not null)
                {
                    try
                    {
                        if (!File.Exists(path) && File.Exists(mainQuarantine))
                        {
                            File.Move(mainQuarantine, path, overwrite: false);
                            mainQuarantine = null;
                            mainMoved = false;
                        }
                    }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { }
                }
                if (backupMoved && backupQuarantine is not null)
                {
                    try
                    {
                        if (!File.Exists(backupPath) && File.Exists(backupQuarantine))
                        {
                            File.Move(backupQuarantine, backupPath, overwrite: false);
                            backupQuarantine = null;
                            backupMoved = false;
                        }
                    }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { }
                }
                persisted.Remove(path);
                BlockWrites(path, "显式恢复未安全完成；已保持写保护并保留原件，请检查文件状态后重新读取。");
                var saved = mainMoved || backupMoved ? " 未能放回的原损坏文件仍保留在 quarantine 路径。" : " 原件已放回或未被移动。";
                return new HomeworkExplicitRestoreResult(false, "显式恢复未完成：" + detail + "。" + saved, mainMoved ? mainQuarantine : null, backupMoved ? backupQuarantine : null);
            }
            finally
            {
                if (temp is not null) TryDelete(temp);
            }
        }
    }

    /// <summary>先备好落定的新主档，确认原损坏字节未变化后保存原件，再替换主档；备份原样保留。</summary>
    private bool TryRestoreFromValidatedBackup<T>(string path, Candidate<T> main, Candidate<T> backup,
        out string? preserved, out string? error) where T : class
    {
        preserved = null;
        error = null;
        string? temp = null;
        var originalQuarantined = false;
        var quarantine = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty,
            Path.GetFileName(path) + ".recovery-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8] + ".bad");
        try
        {
            temp = WriteDurableTemp(path, backup.Json!);
            if (main.Status == HomeworkReadStatus.Corrupt)
            {
                // 仅原损坏字节仍完全一致才移动；外部任务更新过主档时必须放弃本次恢复。
                var current = File.ReadAllBytes(path);
                if (!string.Equals(HashOf(current), main.RawHash, StringComparison.Ordinal) || current.LongLength != main.RawLength)
                {
                    error = "主档在恢复前已被其他任务更新；未覆盖该文件，请重新读取。";
                    return false;
                }
                File.Move(path, quarantine, overwrite: false);
                originalQuarantined = true;
                preserved = quarantine;
            }
            else if (main.Status == HomeworkReadStatus.Missing)
            {
                if (File.Exists(path))
                {
                    error = "恢复前主档路径已被其他任务创建；未覆盖该文件，请重新读取。";
                    return false;
                }
            }
            else
            {
                error = "该读取状态不允许自动恢复。";
                return false;
            }

            File.Move(temp, path, overwrite: false);
            temp = null;
            var written = File.ReadAllBytes(path);
            var restoredHash = HashOf(Utf8NoBom.GetBytes(backup.Json!));
            if (written.LongLength != Utf8NoBom.GetByteCount(backup.Json!) || !string.Equals(HashOf(written), restoredHash, StringComparison.Ordinal))
            {
                error = "恢复后回读校验不一致。";
                BlockWrites(path, "备份恢复后回读校验不一致，已保持写保护。");
                return false;
            }

            persisted[path] = new PersistedState(backup.Json!, restoredHash, written.LongLength, File.GetLastWriteTimeUtc(path));
            writeBlocked.Remove(path);
            Repairs++;
            LastRepair = path;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException or JsonException)
        {
            error = "从备份恢复失败：" + exception.Message;
            // 若原件已经让位但新主档没落位，尽量把未经修改的损坏原件放回；即使回放失败它也仍在 quarantine。
            if (originalQuarantined && !File.Exists(path) && File.Exists(quarantine))
            {
                try { File.Move(quarantine, path, overwrite: false); preserved = null; originalQuarantined = false; }
                catch (Exception) { preserved = quarantine; }
            }
            return false;
        }
        finally
        {
            if (temp is not null) TryDelete(temp);
            if (originalQuarantined && preserved != quarantine && preserved is null) preserved = quarantine;
        }
    }

    private static string WriteDurableTemp(string path, string json)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = Utf8NoBom.GetBytes(json);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
                stream.Position = 0;
                var readBack = new byte[bytes.Length];
                stream.ReadExactly(readBack);
                if (!readBack.AsSpan().SequenceEqual(bytes)) throw new IOException("临时文件回读内容不一致。");
            }
            return temp;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>只在当前磁盘内容仍是本 store 已知版本时允许去重或写入；外部修改明确报冲突。</summary>
    private PersistedCheck CheckPersistedState(string path, string json, out string? error)
    {
        error = null;
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            if (persisted.ContainsKey(path))
            {
                RecordConflict(path);
                BlockWrites(path, "目标文件在写入前被其他程序移除；已停止自动覆盖以保留现有备份，请重新载入确认后再保存。");
                lock (operationGate) error = writeBlocked[path];
                return PersistedCheck.Failed;
            }
            persisted.Remove(path);
            return PersistedCheck.Different;
        }
        catch (DirectoryNotFoundException)
        {
            if (persisted.ContainsKey(path))
            {
                RecordConflict(path);
                BlockWrites(path, "目标文件在写入前被其他程序移除；已停止自动覆盖以保留现有备份，请重新载入确认后再保存。");
                lock (operationGate) error = writeBlocked[path];
                return PersistedCheck.Failed;
            }
            persisted.Remove(path);
            return PersistedCheck.Different;
        }
        catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && Directory.Exists(path))
        {
            RecordConflict(path);
            var directoryConflict = "目标路径现在是目录，无法按作业文件核对；已停止自动覆盖，草稿保留在内存。";
            BlockWrites(path, directoryConflict);
            error = directoryConflict;
            return PersistedCheck.Failed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 这是写入前的瞬时核对失败（如路径刚被目录/占用挡住）；本次不写，但允许环境恢复后重试。
            error = "无法核对磁盘文件身份：" + exception.Message;
            return PersistedCheck.Failed;
        }

        var hash = HashOf(raw);
        if (!persisted.TryGetValue(path, out var state) || state.Length != raw.LongLength || !string.Equals(state.Hash, hash, StringComparison.Ordinal))
        {
            RecordConflict(path);
            BlockWrites(path, "文件已被其他程序修改或无法确认身份；已禁止自动覆盖，请重新载入后再保存。");
            lock (operationGate) error = writeBlocked[path];
            return PersistedCheck.Failed;
        }

        return string.Equals(state.Json, json, StringComparison.Ordinal) ? PersistedCheck.Same : PersistedCheck.Different;
    }

    private void BlockWrites(string path, string reason)
    {
        if (conflicts.TryGetValue(path, out var baseline) && baseline.PreservationError is { } detail)
            reason += " 外部现场： " + detail;
        lock (operationGate) { writeBlocked[path] = reason; }
    }

    /// <summary>只读抓取外部现场并记录确认恢复所依据的精确字节。空/缺失/目录/不可读分别记录，不伪造保留成功。</summary>
    private ConflictBaseline RecordConflict(string path)
    {
        ConflictBaseline baseline;
        try
        {
            if (Directory.Exists(path))
            {
                baseline = new(false, null, "directory", "磁盘目标现在是目录，不是可替换的作业文件。", null, "目录未改动，也没有可另存的作业正文。", ++conflictRevision);
            }
            else if (!File.Exists(path))
            {
                baseline = new(false, null, "missing", "外部文件已被删除（当前不存在）。", null, null, ++conflictRevision);
            }
            else
            {
                var raw = File.ReadAllBytes(path);
                var text = raw.Length == 0 ? string.Empty : Encoding.UTF8.GetString(raw);
                LastConflictPath = null;
                LastConflictError = null;
                PreserveConflictCopy(path, raw);
                baseline = new(true, raw, raw.Length == 0 ? "empty" : "file", text,
                    LastConflictPath, raw.Length == 0 ? "外部文件为空（0 字节）；空内容未被复制成非空副本。" : LastConflictError, ++conflictRevision);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            baseline = new(false, null, "unavailable", "外部目标暂时不可读取：" + exception.Message, null,
                "未取得可比较的外部字节，也未另存现场；请先解决占用/权限，不能确认覆盖。", ++conflictRevision);
        }
        conflicts[path] = baseline;
        return baseline;
    }

    /// <summary>供界面只读对照；返回副本，调用方不能修改 store 的冲突基线。</summary>
    public ConflictInfo? GetConflictInfo(DateOnly date)
    {
        lock (operationGate)
        {
            var path = DayPath(date);
            return conflicts.TryGetValue(path, out var baseline) && writeBlocked.ContainsKey(path)
                ? new ConflictInfo(date, baseline.Kind, baseline.DiskText, baseline.PreservedCopyPath, baseline.PreservationError, baseline.Revision, baseline.Fingerprint)
                : null;
        }
    }

    /// <summary>
    /// 保存标签刷新用：慢写持锁时不得把UI线程卡在磁盘闸门上。无法立即观察时返回 false 保持既有显示，
    /// 由写盘完成后的状态通知再刷新；只读内存中的冲突/阻断记录，不读文件、不清除保护。
    /// </summary>
    internal bool TryObserveBlockedConflict(DateOnly date, out bool blocked)
    {
        blocked = false;
        if (!Monitor.TryEnter(operationGate)) return false;
        try
        {
            var path = DayPath(date);
            blocked = conflicts.ContainsKey(path) && writeBlocked.ContainsKey(path);
            return true;
        }
        finally { Monitor.Exit(operationGate); }
    }

    /// <summary>确认把仍为内存里的完整草稿覆盖外部版本。确认前重读并逐字节对照首次现场；再变化只更新基线并再次阻止。</summary>
    public bool TryConfirmConflictRecovery(DateOnly date, HomeworkDay draft, out string? error)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (operationGate)
        {
            var path = DayPath(date);
            if (!conflicts.TryGetValue(path, out var current))
            {
                error = "当前日期没有待确认的外部写入冲突；未写入。";
                return false;
            }
            return TryConfirmConflictRecoveryCore(date, draft, current.Revision, current.Fingerprint, out error);
        }
    }

    internal bool TryConfirmConflictRecovery(DateOnly date, HomeworkDay draft, long expectedRevision, string expectedFingerprint, out string? error)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (operationGate) return TryConfirmConflictRecoveryCore(date, draft, expectedRevision, expectedFingerprint, out error);
    }

    private bool TryConfirmConflictRecoveryCore(DateOnly date, HomeworkDay draft, long expectedRevision, string expectedFingerprint, out string? error)
    {
        ArgumentNullException.ThrowIfNull(draft);
        {
            error = null;
            var path = DayPath(date);
            if (!conflicts.TryGetValue(path, out var baseline) || !writeBlocked.TryGetValue(path, out var previousBlock))
            {
                error = "当前日期没有待确认的外部写入冲突；未写入。";
                return false;
            }
            if (baseline.Revision != expectedRevision || !string.Equals(baseline.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                error = "冲突对照已在确认前变化；未写入，草稿仍在内存，请重新比较后再确认。";
                return false;
            }
            var verdict = ValidateDay(draft, date);
            if (verdict.Status != HomeworkReadStatus.Valid) { error = verdict.Error ?? "草稿结构无效，未写入。"; return false; }
            string json;
            try { json = JsonSerializer.Serialize(draft, JsonOptions); }
            catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException) { error = exception.Message; return false; }

            // 重新分类磁盘，不依据上次界面的文本或时间戳猜测。空文件与缺失是不同身份。
            var before = RecordConflict(path);
            if (!string.Equals(before.Fingerprint, baseline.Fingerprint, StringComparison.Ordinal))
            {
                error = "磁盘内容在确认恢复前再次变化；已更新只读对照并保留现场，草稿仍在内存，请重新比较后再确认。";
                return false;
            }
            if (before.Kind is not ("file" or "empty" or "missing"))
            {
                error = "磁盘目标当前为目录或不可读取，不能确认覆盖；草稿仍在内存且未写入。";
                return false;
            }

            try
            {
                writeBlocked.Remove(path);
                if (before.Kind == "missing") persisted.Remove(path);
                else
                {
                    var raw = before.Bytes ?? Array.Empty<byte>();
                    persisted[path] = new PersistedState(Encoding.UTF8.GetString(raw), HashOf(raw), raw.LongLength, DateTime.UtcNow);
                }
                if (TryWritePrepared(path, json, out error)) return true;
                // 覆盖失败（如磁盘满/被锁）必须继续保护：即使临时/替换失败，也不能让普通重试绕过再次确认。
                if (!writeBlocked.ContainsKey(path)) writeBlocked[path] = previousBlock;
                return false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                if (!writeBlocked.ContainsKey(path)) writeBlocked[path] = previousBlock;
                error = exception.Message;
                return false;
            }
        }
    }

    internal Action? BeforeReloadConflictReadForTests { get; set; }
    internal Action? AfterReloadConflictReadForTests { get; set; }

    /// <summary>仅测试：已核对授权备份身份、即将无覆盖移入归档前调用；用于模拟确认期间备份变化或未知故障。</summary>
    internal Action<string>? BeforeConfirmDeletionArchiveMoveForTests { get; set; }
    /// <summary>仅测试：旧备份已原子移出自动恢复范围后、交接冲突标志前调用；用于模拟归档中断及幂等重试。</summary>
    internal Action<string>? AfterConfirmDeletionArchiveMoveForTests { get; set; }

    private static string ConflictFingerprint(string kind, string? rawHash) =>
        kind + ":" + (rawHash ?? HashOf(Array.Empty<byte>()));

    /// <summary>只读捕获 .bak 原件身份：普通文件保留原字节哈希；缺失、目录/链接、不可读分别显式区分，绝不跟随或修复。</summary>
    private static ConflictBackupSnapshot CaptureBackupSnapshot(string backupPath)
    {
        try
        {
            var parent = Path.GetDirectoryName(backupPath)!;
            var name = Path.GetFileName(backupPath);
            bool exists;
            try
            {
                exists = Directory.Exists(parent) && Directory.EnumerateFileSystemEntries(parent, name, SearchOption.TopDirectoryOnly)
                    .Any(entry => string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase));
            }
            catch (DirectoryNotFoundException) { exists = false; }
            if (!exists) return new("missing", null, null);
            var attributes = File.GetAttributes(backupPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return new("unsafe", null, "备份路径是目录或重解析点，不能把未知目标当旧备份归档；请先人工核对。");
            var raw = File.ReadAllBytes(backupPath);
            return new("file", raw.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + HashOf(raw), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return new("unsafe", null, "旧备份当前无法安全只读核对：" + exception.Message + "；未归档、未解除保护。");
        }
    }

    private ConfirmedDeletionArchivePending? FindPendingArchive(string path, long revision, string mainFingerprint)
    {
        if (!pendingDeletionArchives.TryGetValue(path, out var pending)) return null;
        return pending.Revision == revision && string.Equals(pending.MainFingerprint, mainFingerprint, StringComparison.Ordinal)
            ? pending : null;
    }

    /// <summary>
    /// 初次移动后与同一授权重试共用：按授权日期、归档根归属、普通目录/文件类型、长度和 SHA-256 逐项核验。
    /// 仅用于发布归档成功证据；损坏的备份仍按不可解析的原始字节核验，不要求它是合法 JSON。
    /// </summary>
    private bool TryVerifyConfirmedDeletionArchive(ConfirmedDeletionArchivePending pending, out string? error)
    {
        error = null;
        try
        {
            var archiveRoot = Path.GetFullPath(RecoveryArchiveDirectory);
            var expectedDayDirectory = Path.Combine(archiveRoot, HomeworkDay.Format(pending.Date));
            var archiveFullPath = Path.GetFullPath(pending.ArchivePath);
            var actualDayDirectory = Path.GetDirectoryName(archiveFullPath);
            var fileName = Path.GetFileName(archiveFullPath);
            var prefix = HomeworkDay.Format(pending.Date) + "-";
            if (!string.Equals(actualDayDirectory, expectedDayDirectory, StringComparison.OrdinalIgnoreCase)
                || !fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !fileName.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase)
                || fileName.Length <= prefix.Length + ".json.bak".Length)
            {
                error = "归档路径不属于本次授权日期的预期归档位置；草稿、授权上下文、冲突对照与写保护均保留，不能报告原样保留或完成删除。";
                return false;
            }
            foreach (var directory in new[] { archiveRoot, expectedDayDirectory })
            {
                if (!Directory.Exists(directory))
                {
                    error = "已核验移动的旧备份归档目录当前缺失；草稿、授权上下文、冲突对照与写保护均保留，不能报告原样保留或完成删除。";
                    return false;
                }
                var attributes = File.GetAttributes(directory);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                {
                    error = "旧备份归档路径或其父目录不是普通真实目录，拒绝跟随核验；草稿、授权上下文、冲突对照与写保护均保留。";
                    return false;
                }
            }
            var archived = CaptureBackupSnapshot(archiveFullPath);
            if (archived.Kind != "file" || !string.Equals(archived.Fingerprint, pending.BackupFingerprint, StringComparison.Ordinal))
            {
                error = archived.Kind == "unsafe" && archived.Error is not null
                    ? "归档副本未能核验：" + archived.Error + " 草稿、授权上下文、冲突对照与写保护均保留，不能报告原样保留或完成删除。"
                    : "归档副本已缺失或原始字节与授权备份不一致（长度/内容指纹不符）；草稿、授权上下文、冲突对照与写保护均保留，不能报告原样保留或完成删除。";
                return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException or ArgumentException)
        {
            error = "归档副本未能完成只读核验：" + exception.Message + "；草稿、授权上下文、冲突对照与写保护均保留，不能报告原样保留或完成删除。";
            return false;
        }
    }

    /// <summary>
    /// 确认删除时先核对备份身份再无覆盖原子移出自动恢复范围。崩溃/抛错后若移出已成功，只允许同一授权编号读取
    /// 内存归档完成证据收尾，不重复移动；任何身份变化都更新冲突对照并要求重新确认。
    /// </summary>
    private bool TryArchiveConfirmedDeletionBackup(string path, DateOnly date, long expectedRevision,
        string mainFingerprint, ConflictBackupSnapshot authorized, out string? archivePath, out string? error)
    {
        archivePath = null;
        error = null;
        LastArchivedBackupPath = null;
        var backupPath = path + ".bak";
        var pending = FindPendingArchive(path, expectedRevision, mainFingerprint);
        var current = CaptureBackupSnapshot(backupPath);
        if (pending is not null)
        {
            // 只有本次授权对应的归档副本仍可读、路径归属正确且原始字节逐项一致，才承认上次移动已完成。
            if (!TryVerifyConfirmedDeletionArchive(pending, out var verifyError)) { error = verifyError; return false; }
            if (current.Kind != "missing")
            {
                RecordConflict(path);
                error = "上次授权的旧备份已核验归档并保留；其后自动恢复路径又出现新内容。已更新对照并保留新备份与草稿，请重新比较并单独确认，绝不再次移动或覆盖旧归档。";
                return false;
            }
            LastArchivedBackupPath = pending.ArchivePath;
            archivePath = pending.ArchivePath;
            return true;
        }
        if (authorized.Kind == "unsafe" || current.Kind == "unsafe")
        {
            error = authorized.Error ?? current.Error ?? "旧备份无法安全归档；保留备份、草稿与写保护。";
            return false;
        }
        if (!string.Equals(authorized.Kind, current.Kind, StringComparison.Ordinal)
            || !string.Equals(authorized.Fingerprint, current.Fingerprint, StringComparison.Ordinal))
        {
            RecordConflict(path);
            error = "旧备份内容在确认期间已变化；已更新冲突对照并保留新备份与草稿，请重新确认后再归档。";
            return false;
        }
        if (current.Kind == "missing") return true;

        try
        {
            BeforeConfirmDeletionArchiveMoveForTests?.Invoke(backupPath);
            var recheck = CaptureBackupSnapshot(backupPath);
            if (recheck.Kind != "file" || !string.Equals(recheck.Fingerprint, authorized.Fingerprint, StringComparison.Ordinal))
            {
                RecordConflict(path);
                error = "旧备份在归档移动前再次变化；未移动新内容，已更新对照并保留草稿与写保护，请重新确认。";
                return false;
            }
            if (File.Exists(RecoveryArchiveDirectory) && (File.GetAttributes(RecoveryArchiveDirectory) & FileAttributes.ReparsePoint) == 0)
            { error = "旧备份归档位置被普通文件占用；备份、草稿与写保护均保留。"; return false; }
            Directory.CreateDirectory(RecoveryArchiveDirectory);
            if ((File.GetAttributes(RecoveryArchiveDirectory) & FileAttributes.ReparsePoint) != 0)
            { error = "旧备份归档根是重解析点；拒绝跟随，备份、草稿与写保护均保留。"; return false; }
            var dayDirectory = Path.Combine(RecoveryArchiveDirectory, HomeworkDay.Format(date));
            Directory.CreateDirectory(dayDirectory);
            if ((File.GetAttributes(dayDirectory) & FileAttributes.ReparsePoint) != 0)
            { error = "旧备份归档日目录是重解析点；拒绝跟随，备份、草稿与写保护均保留。"; return false; }
            var destination = Path.Combine(dayDirectory, HomeworkDay.Format(date) + "-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff") + "-" + Guid.NewGuid().ToString("N") + ".json.bak");
            File.Move(backupPath, destination, overwrite: false);
            var pendingArchive = new ConfirmedDeletionArchivePending(expectedRevision, date, mainFingerprint, authorized.Fingerprint!, destination);
            pendingDeletionArchives[path] = pendingArchive;
            if (!TryVerifyConfirmedDeletionArchive(pendingArchive, out var verifyError)) { error = verifyError; return false; }
            LastArchivedBackupPath = destination;
            if (AfterConfirmDeletionArchiveMoveForTests is { } afterMove)
            {
                try { afterMove(destination); }
                catch (Exception hookException) when (hookException is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    error = "旧备份已无覆盖归档到 " + destination + "，但确认交接在收尾前中断；草稿、写保护与冲突对照仍保留，可再次确认完成同一归档交接。";
                    return false;
                }
            }
            archivePath = destination;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            error = "旧备份归档未安全完成：" + exception.Message + "；未解除冲突、未丢草稿，原备份仍在自动恢复路径或已完成唯一归档时等待同一授权重试。";
            return false;
        }
    }

    /// <summary>
    /// 只读取得重载候选：核对授权时冲突编号/指纹，并逐字节核对仍是当时展示的外部版本。
    /// 正文只在返回值；Remember、persisted、writeBlocked、conflicts 均不提前改变。
    /// 若外部已变化，RecordConflict 只更新只读对照与保留副本，不丢弃草稿。
    /// </summary>
    internal ConflictReloadCandidate ReadConflictReloadCandidate(DateOnly date, long expectedRevision, string expectedFingerprint)
    {
        BeforeReloadConflictReadForTests?.Invoke();
        lock (operationGate)
        {
            var path = DayPath(date);
            if (!conflicts.TryGetValue(path, out var baseline) || !writeBlocked.ContainsKey(path))
                return new(HomeworkReadStatus.TemporarilyUnavailable, null, false, null, "当前日期没有待重新载入的外部冲突；草稿与写保护保持不变。");
            if (baseline.Revision != expectedRevision || !string.Equals(baseline.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
                return new(HomeworkReadStatus.Corrupt, null, false, null, "冲突对照已在重新载入前变化；草稿仍在内存，请重新比较后再确认。");

            var main = Probe<HomeworkDay>(path, candidate => ValidateDay(candidate, date));
            var backupSnapshot = main.Status == HomeworkReadStatus.Missing ? CaptureBackupSnapshot(path + ".bak") : null;
            AfterReloadConflictReadForTests?.Invoke();
            var kind = main.Status == HomeworkReadStatus.Valid ? "file"
                : main.Status == HomeworkReadStatus.Missing ? "missing"
                : main.RawHash is not null ? "file" : null;
            if (kind is null)
                return new(main.Status, null, false, null, "外部文件当前不可作为有效作业重新载入：" + (main.Error ?? main.Status.ToString()) + "。草稿仍在内存，未丢弃，写保护仍保留。");
            var fingerprint = ConflictFingerprint(kind, main.RawHash);
            if (!string.Equals(fingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                var updated = RecordConflict(path);
                var reason = updated.Kind == "missing"
                    ? "外部文件在重新载入前已被删除；已更新只读对照并保留现场，草稿仍在内存。"
                    : "外部文件内容在重新载入前已再次变化；已更新只读对照并保留现场，草稿仍在内存，请重新比较。";
                if (main.Status is not (HomeworkReadStatus.Valid or HomeworkReadStatus.Missing) && main.Error is not null)
                    reason += " 当前读取状态：" + main.Error;
                return new(HomeworkReadStatus.Corrupt, null, false, null, reason);
            }
            if (main.Status == HomeworkReadStatus.Valid)
                return new(HomeworkReadStatus.Valid, main.Value, false, fingerprint, null);
            if (main.Status == HomeworkReadStatus.Missing)
                return new(HomeworkReadStatus.Missing, null, true, fingerprint, null, backupSnapshot);
            return new(main.Status, null, false, fingerprint, "外部文件当前不可作为有效作业重新载入：" + (main.Error ?? main.Status.ToString()) + "。草稿仍在内存，未丢弃，写保护仍保留。");
        }
    }

    /// <summary>
    /// 在调用方独占交接并再次核对会话后提交：只接受与只读候选逐字节相同、且仍是授权编号的外部版本。
    /// 成功才清除该路径写保护/冲突并更新内存持久化记录；读失败、变化或不可读都不清除。
    /// </summary>
    internal bool TryCommitConflictReload(DateOnly date, long expectedRevision, string expectedFingerprint,
        ConflictReloadCandidate candidate, out string? error)
        => TryCommitConflictReload(date, expectedRevision, expectedFingerprint, candidate, out error, out _);

    internal bool TryCommitConflictReload(DateOnly date, long expectedRevision, string expectedFingerprint,
        ConflictReloadCandidate candidate, out string? error, out string? archivedBackupPath)
    {
        error = null;
        archivedBackupPath = null;
        lock (operationGate)
        {
            var path = DayPath(date);
            if (!conflicts.TryGetValue(path, out var baseline) || !writeBlocked.ContainsKey(path))
            {
                error = "重新载入交接前写保护或冲突记录已不存在；草稿未被放弃。";
                return false;
            }
            if (baseline.Revision != expectedRevision || !string.Equals(baseline.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                error = "冲突对照在重新载入交接前已变化；草稿仍在内存，请重新比较后再确认。";
                return false;
            }
            var recheck = Probe<HomeworkDay>(path, day => ValidateDay(day, date));
            var kind = recheck.Status == HomeworkReadStatus.Valid ? "file"
                : recheck.Status == HomeworkReadStatus.Missing ? "missing"
                : recheck.RawHash is not null ? "file" : null;
            if (kind is null)
            {
                error = "外部文件在重新载入交接前暂时不可读取：" + (recheck.Error ?? recheck.Status.ToString()) + "。草稿仍在内存，写保护仍保留，可稍后重试。";
                return false;
            }
            var fingerprint = ConflictFingerprint(kind, recheck.RawHash);
            if (candidate.Fingerprint is null || !string.Equals(fingerprint, candidate.Fingerprint, StringComparison.Ordinal)
                || !string.Equals(fingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                RecordConflict(path);
                error = "磁盘内容在重新载入交接前再次变化；已更新只读对照并保留现场、草稿和写保护，请重新比较后再确认。";
                return false;
            }
            if (candidate.IsMissing)
            {
                if (recheck.Status != HomeworkReadStatus.Missing) { error = "外部文件状态在交接时不一致；草稿仍在内存，写保护仍保留。"; return false; }
                if (candidate.Backup is null)
                {
                    error = "确认删除前没有捕获旧备份身份；未解除保护，请重新比较后再确认。";
                    return false;
                }
                // 用户明确删除与主档意外丢失的分界：先确保旧备份离开自动恢复范围，再解除冲突。
                if (!TryArchiveConfirmedDeletionBackup(path, date, expectedRevision, expectedFingerprint, candidate.Backup, out archivedBackupPath, out error))
                    return false;
                // 归档核验后、解除任何保护前再次确认真实主档路径与自动恢复路径都仍为空。钩子或并发第三版可能在此前重建。
                var mainAfterArchive = CaptureBackupSnapshot(path);
                var backupAfterArchive = CaptureBackupSnapshot(path + ".bak");
                if (mainAfterArchive.Kind != "missing" || backupAfterArchive.Kind != "missing")
                {
                    pendingDeletionArchives.Remove(path);
                    RecordConflict(path);
                    archivedBackupPath = null;
                    error = "旧备份已核验并保留在归档中，但解除保护前主档或自动恢复路径出现了新版本；已重新建立只读冲突对照，保留新版本、草稿与写保护，请重新比较后再确认，不能按缺失直接清空。";
                    return false;
                }
                persisted.Remove(path);
            }
            else
            {
                if (recheck.Status != HomeworkReadStatus.Valid || candidate.Value is null) { error = "外部文件当前不可作为有效作业交接；草稿仍在内存，写保护仍保留。"; return false; }
                Remember(path, recheck);
            }
            pendingDeletionArchives.Remove(path);
            writeBlocked.Remove(path);
            conflicts.Remove(path);
            LastConflictPath = null;
            LastConflictError = null;
            LastArchivedBackupPath = archivedBackupPath;
            return true;
        }
    }

    /// <summary>兼容直接调用：同一次存储闸门下完成只读候选与交接；界面/会话应使用两阶段API以便核对代次。</summary>
    public bool TryReloadDayAfterConflict(DateOnly date, out HomeworkDay? value, out string? error)
        => TryReloadDayAfterConflict(date, acceptExternalDeletion: false, out value, out error);

    /// <summary>兼容直接调用：只有调用方显式接受删除且候选仍绑定本次冲突编号/指纹时才可归档旧备份并清空。</summary>
    public bool TryReloadDayAfterConflict(DateOnly date, bool acceptExternalDeletion, out HomeworkDay? value, out string? error)
    {
        long revision;
        string fingerprint;
        lock (operationGate)
        {
            var path = DayPath(date);
            if (!conflicts.TryGetValue(path, out var baseline) || !writeBlocked.ContainsKey(path))
            {
                value = null;
                error = "当前日期没有待重新载入的外部冲突。";
                return false;
            }
            revision = baseline.Revision;
            fingerprint = baseline.Fingerprint;
        }
        var candidate = ReadConflictReloadCandidate(date, revision, fingerprint);
        if (candidate.Fingerprint is null || candidate.Status is not (HomeworkReadStatus.Valid or HomeworkReadStatus.Missing))
        {
            value = null;
            error = candidate.Error ?? "外部文件当前不可作为有效作业重新载入；草稿仍在内存，未丢弃。";
            return false;
        }
        if (candidate.IsMissing && !acceptExternalDeletion)
        {
            value = null;
            error = "外部主档已被删除；普通重载不会接受删除。必须由调用方显式确认接受外部删除，并仍绑定当前冲突编号和现场指纹，才允许归档旧备份并解除保护。";
            return false;
        }
        if (!TryCommitConflictReload(date, revision, fingerprint, candidate, out error))
        {
            value = null;
            return false;
        }
        value = candidate.Value;
        return true;
    }

    public string SuggestedConflictDraftPath(DateOnly date) =>
        Path.Combine(root, "drafts", "homework-" + HomeworkDay.Format(date) + "-draft-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + ".json");

    /// <summary>把当前内存草稿完整另存到独立新文件；同 schema 包含日期、全部科目、正文与样式。绝不改主档或解除冲突阻断。</summary>
    public bool TrySaveDraftCopy(HomeworkDay draft, string destinationPath, out string? savedPath, out string? error)
    {
        ArgumentNullException.ThrowIfNull(draft);
        savedPath = null;
        error = null;
        lock (operationGate)
        {
            if (string.IsNullOrWhiteSpace(destinationPath)) { error = "请选择独立的草稿保存位置。"; return false; }
            if (HomeworkDay.Parse(draft.Date) is not { } date) { error = "草稿日期无效，未另存。"; return false; }
            var verdict = ValidateDay(draft, date);
            if (verdict.Status != HomeworkReadStatus.Valid) { error = verdict.Error ?? "草稿结构无效，未另存。"; return false; }
            string full;
            try { full = Path.GetFullPath(destinationPath); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { error = "草稿保存位置无效：" + exception.Message; return false; }
            foreach (var protectedPath in new[] { DayPath(date), DayPath(date) + ".bak", SettingsPath, SettingsPath + ".bak" })
            {
                if (string.Equals(full, Path.GetFullPath(protectedPath), StringComparison.OrdinalIgnoreCase))
                {
                    error = "不能把草稿另存到正式数据或备份路径；请选择独立文件。";
                    return false;
                }
            }
            if (Directory.Exists(full)) { error = "所选位置是目录，不是可保存草稿的文件。"; return false; }
            if (File.Exists(full)) { error = "所选草稿文件已存在；为保留原件不覆盖，请另取一个文件名。"; return false; }
            string json;
            try { json = JsonSerializer.Serialize(draft, JsonOptions); }
            catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException) { error = exception.Message; return false; }
            string? temp = null;
            try
            {
                temp = WriteDurableTemp(full, json);
                File.Move(temp, full, overwrite: false);
                temp = null;
                var bytes = Utf8NoBom.GetBytes(json);
                var readBack = File.ReadAllBytes(full);
                if (!readBack.AsSpan().SequenceEqual(bytes))
                {
                    error = "草稿文件已生成但回读不一致；内存草稿未丢弃，请保留该文件并另存新位置。";
                    return false;
                }
                var check = JsonSerializer.Deserialize<HomeworkDay>(StrictUtf8.GetString(readBack), JsonOptions);
                var checkVerdict = ValidateDay(check, date);
                if (checkVerdict.Status != HomeworkReadStatus.Valid)
                {
                    error = "草稿文件回读验证失败：" + (checkVerdict.Error ?? "结构无效");
                    return false;
                }
                savedPath = full;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException or JsonException)
            {
                error = "草稿另存失败：" + exception.Message + "。内存草稿仍保留，未放弃编辑。";
                return false;
            }
            finally { if (temp is not null) TryDelete(temp); }
        }
    }

    private bool TryWrite<T>(string path, T value, out string? error) where T : class
    {
        lock (operationGate)
        {
            error = null;
            if (writeBlocked.TryGetValue(path, out var blocked))
            {
                error = blocked;
                return false;
            }
            string json;
            try { json = JsonSerializer.Serialize(value, JsonOptions); }
            catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
            {
                error = exception.Message;
                return false;
            }
            var state = CheckPersistedState(path, json, out error);
            if (state == PersistedCheck.Same) { SkippedWrites++; return true; }
            if (state == PersistedCheck.Failed) return false;
            return TryWritePrepared(path, json, out error);
        }
    }

    private bool TryWritePrepared(string path, string json, out string? error)
    {
        lock (operationGate)
        {
            error = null;
            if (writeBlocked.TryGetValue(path, out var blocked)) { error = blocked; return false; }
            // 在真正切换前再核对磁盘身份，缩小“检查后文件被别人改动”的窗口。
            var state = CheckPersistedState(path, json, out error);
            if (state == PersistedCheck.Failed) return false;
            if (state == PersistedCheck.Same) { SkippedWrites++; return true; }
            BeforeWriteForTests?.Invoke(path);

            // 合作写者（同根目录的所有 HomeworkStore）共用一把互斥，串行执行发布；跨进程/任意外部写者无法被锁住，
            // 因此发布前还要按已确认身份复核目标，发现变化就保留现场并报告冲突，而不是声称普通检查消除了竞争。
            lock (RootGate)
            {
                string? temp = null;
                try
                {
                    if (!TryCapturePublishTarget(path, out var hadTarget, out var expectedBytes, out var targetError))
                    {
                        error = targetError;
                        return false;
                    }

                    temp = WriteDurableTemp(path, json);

                    // 临时文件已落盘，正式发布前最后复核目标仍是刚才捕获/此前已确认的那一份。
                    if (!TargetStillMatches(path, hadTarget, expectedBytes, out var changedBytes))
                    {
                        var conflict = "写入发布前检测到其他程序修改了目标文件；已保留替换前内容并停止自动覆盖，请重新载入比较或显式恢复。";
                        RecordConflict(path);
                        BlockWrites(path, conflict);
                        error = conflict;
                        return false;
                    }

                    if (hadTarget)
                    {
                        if (!persisted.ContainsKey(path))
                        {
                            error = "目标文件身份未知，已禁止覆盖，请重新载入后再保存。";
                            BlockWrites(path, error);
                            return false;
                        }
                        File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
                        temp = null;
                    }
                    else
                    {
                        File.Move(temp, path, overwrite: false);
                        temp = null;
                        try { File.Copy(path, path + ".bak", overwrite: true); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                    }

                    // 已发布待校验：先推进内存身份到本次写出的字节。随后即使回读暂时失败，下一轮也会把磁盘上的
                    // 这份内容识别为“自己刚写的”，继续校验或在暂时不可读时等待，而不会误报外部冲突或重复覆盖。
                    var writtenBytes = Utf8NoBom.GetBytes(json);
                    var writtenHash = HashOf(writtenBytes);
                    persisted[path] = new PersistedState(json, writtenHash, writtenBytes.LongLength, DateTime.UtcNow);
                    writeBlocked.Remove(path);
                    LastConflictPath = null;

                    byte[] raw;
                    string hash;
                    try
                    {
                        AfterPublishBeforeVerifyForTests?.Invoke(path);
                        raw = File.ReadAllBytes(path);
                        hash = HashOf(raw);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        error = "已发布待校验：" + exception.Message + "。新内容已写入目标但尚未完成回读；下一次保存会先按已写入内容核对身份，不会把它误判为外部冲突。";
                        return false;
                    }

                    if (raw.LongLength != writtenBytes.LongLength || !string.Equals(hash, writtenHash, StringComparison.Ordinal))
                    {
                        persisted.Remove(path);
                        var conflict = "已发布待校验但回读内容不一致，目标可能被其他程序并发修改；已停止自动覆盖，请重新载入比较或显式恢复。";
                        RecordConflict(path);
                        BlockWrites(path, conflict);
                        error = conflict;
                        return false;
                    }

                    persisted[path] = new PersistedState(json, hash, raw.LongLength, File.GetLastWriteTimeUtc(path));
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                {
                    error = exception.Message;
                    return false;
                }
                finally
                {
                    if (temp is not null) TryDelete(temp);
                }
            }
        }
    }

    /// <summary>
    /// 发布前捕获目标现场：已确认过身份的目标必须仍与 persisted 记录一致；未确认身份但已存在的目标不得覆盖；
    /// 此前存在且已被外部移除的目标视为冲突，不静默重建。
    /// </summary>
    private bool TryCapturePublishTarget(string path, out bool hadTarget, out byte[] expectedBytes, out string? error)
    {
        hadTarget = false;
        expectedBytes = Array.Empty<byte>();
        error = null;
        try
        {
            if (File.Exists(path))
            {
                var raw = File.ReadAllBytes(path);
                if (!persisted.TryGetValue(path, out var known) || known.Length != raw.LongLength
                    || !string.Equals(known.Hash, HashOf(raw), StringComparison.Ordinal))
                {
                    error = persisted.ContainsKey(path)
                        ? "写入发布前检测到其他程序修改了目标文件；已保留替换前内容并停止自动覆盖，请重新载入比较或显式恢复。"
                        : "目标文件身份未知，已禁止覆盖，请重新载入后再保存。";
                    if (persisted.ContainsKey(path)) RecordConflict(path);
                    BlockWrites(path, error);
                    return false;
                }
                hadTarget = true;
                expectedBytes = raw;
                return true;
            }

            if (persisted.ContainsKey(path))
            {
                RecordConflict(path);
                error = "目标文件在写入前被其他程序移除；已停止自动覆盖以保留现有备份，请重新载入确认后再保存。";
                BlockWrites(path, error);
                return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = "无法在发布前核对目标文件身份：" + exception.Message;
            return false;
        }
    }

    private static bool TargetStillMatches(string path, bool hadTarget, byte[] expectedBytes, out byte[] currentBytes)
    {
        currentBytes = Array.Empty<byte>();
        try
        {
            if (!File.Exists(path))
                return !hadTarget;
            currentBytes = File.ReadAllBytes(path);
            if (!hadTarget || currentBytes.LongLength != expectedBytes.LongLength)
                return false;
            for (var i = 0; i < expectedBytes.Length; i++)
            {
                if (currentBytes[i] != expectedBytes[i])
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>把外部写入的替换前内容另存为同目录 .conflict-*.json 现场副本；只记录字节，不改动目标本身。</summary>
    private void PreserveConflictCopy(string path, byte[] bytes)
    {
        if (bytes.Length == 0)
            return;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var conflictPath = path + ".conflict-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8] + ".json";
            using var stream = new FileStream(conflictPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            LastConflictPath = conflictPath;
            LastConflictError = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastConflictPath = null;
            LastConflictError = exception.Message;
        }
    }

}
