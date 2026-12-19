using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Storage;

/// <summary>
/// 作业数据的本地存储。每天一个 JSON 文件，写入走「临时文件 + 原子替换」，
/// 主文件损坏时回退到 .bak，任何失败都返回错误字符串而不是抛异常。
/// </summary>
public sealed class HomeworkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly string root;

    /// <summary>每个路径上次写入的 JSON，用于跳过内容未变的重复落盘。</summary>
    private readonly Dictionary<string, string> lastWritten = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// lastWritten 会被 UI 线程（切换日期）和后台保存任务同时读写，普通 Dictionary 并发写
    /// 可能抛异常或损坏内部状态，因此字典访问单独加锁；写盘本身不在这把锁里。
    /// </summary>
    private readonly object writtenGate = new();

    /// <summary>
    /// 因"存在但读不出来"（被占用/权限不足）而暂时禁止覆盖的文件。
    /// 读失败与"文件不存在"必须分开处理：前者如果当成空数据处理，下一次保存就会把
    /// 用户原本完好的作业覆盖成旧内容或空内容，而且界面上不会出现任何错误。
    /// </summary>
    private readonly HashSet<string> writeBlocked = new(StringComparer.OrdinalIgnoreCase);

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

    public BoardSettings LoadSettings()
    {
        // 设置文件也有 .bak（TryWrite 用 File.Replace 生成），主文件损坏时必须回退，
        // 否则会静默回到默认值，并在下一次保存时把默认值写成新 .bak，原设置彻底丢失。
        var settings = TryRead<BoardSettings>(SettingsPath);
        if (settings is null)
        {
            settings = TryRead<BoardSettings>(SettingsPath + ".bak");
            if (settings is not null)
            {
                // 同 LoadDay：先把主文件修好，避免下一次保存把唯一的好备份撞掉。
                RestoreFromBackup(SettingsPath, settings);
            }
        }

        settings ??= new BoardSettings();
        settings.Normalize();
        return settings;
    }

    public bool TrySaveSettings(BoardSettings settings, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        return TryWrite(SettingsPath, settings, out error);
    }

    /// <summary>读取某天；主文件损坏回退 .bak，都不可用则返回空数据。</summary>
    public HomeworkDay LoadDay(DateOnly date, BoardSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var path = DayPath(date);
        var day = TryRead<HomeworkDay>(path);
        if (day is null)
        {
            day = TryRead<HomeworkDay>(path + ".bak");
            if (day is not null)
            {
                // 主文件损坏、备份完好：必须立刻把备份写回主文件。
                // 否则下一次保存会走 File.Replace(temp, path, path + ".bak")，
                // 把这份损坏的主文件挪成 .bak，覆盖掉目前唯一的好副本。
                RestoreFromBackup(path, day);
            }
        }

        if (day is null)
        {
            return HomeworkDay.Create(date, settings.ClassName, settings.VisibleSubjects, settings.Template);
        }

        day.Date = HomeworkDay.Format(date);
        if (string.IsNullOrWhiteSpace(day.ClassName))
        {
            day.ClassName = settings.ClassName;
        }

        day.EnsureEntries(settings.VisibleSubjects);
        return day;
    }

    public bool TrySaveDay(HomeworkDay day, out string? error)
    {
        ArgumentNullException.ThrowIfNull(day);
        if (HomeworkDay.Parse(day.Date) is null)
        {
            error = "日期格式无效：" + day.Date;
            return false;
        }

        var path = Path.Combine(DaysDirectory, day.Date + ".json");

        // 连 UpdatedAt 都没变（内容完全一致）才跳过；这一步先于更新时间戳，
        // 否则每次都因时间戳变化而必然落盘。
        var snapshot = JsonSerializer.Serialize(day, JsonOptions);
        if (lastWritten.TryGetValue(path, out var previous) && previous == snapshot)
        {
            SkippedWrites++;
            error = null;
            return true;
        }

        day.UpdatedAt = DateTimeOffset.Now;
        return TryWrite(path, day, out error);
    }

    /// <summary>清理过旧的每日文件，返回删除数量。失败时静默返回 0，不影响使用。</summary>
    public int Prune(int keepDays = 180)
    {
        if (keepDays < 1)
        {
            keepDays = 180;
        }

        var cutoff = DateOnly.FromDateTime(DateTime.Today).AddDays(-keepDays);
        var removed = 0;
        try
        {
            if (!Directory.Exists(DaysDirectory))
            {
                return 0;
            }

            foreach (var file in Directory.EnumerateFiles(DaysDirectory, "*.json"))
            {
                var parsed = HomeworkDay.Parse(Path.GetFileNameWithoutExtension(file));
                if (parsed is null || parsed >= cutoff)
                {
                    continue;
                }

                if (TryDelete(file))
                {
                    removed++;
                }

                TryDelete(file + ".bak");
            }
        }
        catch (IOException)
        {
            return removed;
        }
        catch (UnauthorizedAccessException)
        {
            return removed;
        }

        return removed;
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

    private T? TryRead<T>(string path)
        where T : class
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                RecordCorruption(path, "文件为空");
                return null;
            }

            var parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
            // 读成功就解除封锁：之前的失败很可能只是杀软/同步盘的瞬时占用。
            lock (writtenGate)
            {
                writeBlocked.Remove(path);
            }

            return parsed;
        }
        catch (IOException exception)
        {
            RecordCorruption(path, exception.Message);
            BlockWrites(path);
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            RecordCorruption(path, exception.Message);
            BlockWrites(path);
            return null;
        }
        catch (JsonException exception)
        {
            RecordCorruption(path, exception.Message);
            return null;
        }
        catch (NotSupportedException exception)
        {
            RecordCorruption(path, exception.Message);
            return null;
        }
    }

    /// <summary>记录读取失败。旧实现把损坏/权限错误全吞成 null，用户只看到"数据没了"。</summary>
    private void RecordCorruption(string path, string reason)
    {
        CorruptReads++;
        LastCorruption = path + ": " + reason;
    }

    /// <summary>标记该路径在成功读取之前不允许写入，避免把读不到的旧数据覆盖掉。</summary>
    /// <summary>
    /// 用备份内容就地修复损坏的主文件。直接覆盖而不是走 TryWrite：TryWrite 的
    /// File.Replace 会先把当前（损坏的）主文件挪成 .bak，正好毁掉要救的那份备份。
    /// </summary>
    private void RestoreFromBackup<T>(string path, T value)
    {
        try
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".restore";
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
            lastWritten[path] = json;
            Repairs++;
            LastRepair = path;
        }
        catch (Exception exception)
        {
            // 恢复失败不影响读出来的数据，只是主文件仍然是坏的；记录下来供启动日志上报。
            LastCorruption = path + ": restore failed: " + exception.Message;
        }
    }

    private void BlockWrites(string path)
    {
        lock (writtenGate)
        {
            writeBlocked.Add(path);
        }
    }

    private bool TryWrite<T>(string path, T value, out string? error)
    {
        error = null;

        lock (writtenGate)
        {
            if (writeBlocked.Contains(path))
            {
                // 宁可这次保存失败并让界面报错，也不能用可能为空的旧数据覆盖用户文件。
                error = "该数据文件当前读不出来（可能被其它程序占用或权限不足），已跳过写入以免覆盖原文件。";
                return false;
            }
        }

        try
        {
            string json;
            try
            {
                json = JsonSerializer.Serialize(value, JsonOptions);
            }
            catch (InvalidOperationException)
            {
                // 序列化期间 UI 线程往 Day.Entries 里加了条目（编辑页直接改集合）。
                // 重试一次即可覆盖这种瞬时窗口；仍失败就由外层报错，绝不静默丢弃。
                json = JsonSerializer.Serialize(value, JsonOptions);
            }

            // 内容没变就不落盘：编辑页的自动保存会频繁触发，跳过无意义的写盘能少一次
            // 临时文件 + 原子替换 + .bak 的磁盘往返。
            lock (writtenGate)
            {
                if (lastWritten.TryGetValue(path, out var previous) && previous == json)
                {
                    // 只有磁盘上确实还有这份内容才能算"已保存"。文件被外部删除/移走时
                    // 直接返回 true 会让界面显示"已保存 HH:mm:ss"，而磁盘其实是空的。
                    if (File.Exists(path))
                    {
                        SkippedWrites++;
                        return true;
                    }
                }
            }

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + ".tmp";
            File.WriteAllText(temp, json);

            if (File.Exists(path))
            {
                File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
                // 第一份数据同样需要备份：File.Replace 只在目标已存在时才生成 .bak，
                // 只写一次的学生第一次就把文件写坏，就一份可回退的副本都没有了。
                try
                {
                    File.Copy(path, path + ".bak", overwrite: true);
                }
                catch (IOException)
                {
                    // 备份失败不影响这份数据本身已经安全落盘。
                }
            }

            lock (writtenGate)
            {
                lastWritten[path] = json;
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or JsonException)
        {
            error = exception.Message;
            return false;
        }
    }
}
