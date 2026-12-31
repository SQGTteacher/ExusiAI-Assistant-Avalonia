using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia;

internal sealed class AppSettings
{
    // 默认纯色：不支持系统材质的机器上，Mica 无法真正生效。
    // 键 "acrylic" 是兼容旧配置的历史名称，界面与实现均为 Mica。
    public string Backdrop { get; set; } = "solid";

    /// <summary>外观主题：dark / light / system。</summary>
    public string Theme { get; set; } = "dark";

    public bool Topmost { get; set; }

    public bool MinimizeToTrayOnClose { get; set; }

    public bool RestoreGeometry { get; set; } = true;

    /// <summary>以高优先级进程优先级启动（下次启动生效）。</summary>
    public bool HighPriorityStartup { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public int X { get; set; } = int.MinValue;

    public int Y { get; set; } = int.MinValue;

    public Dictionary<string, string> ClassIsland { get; set; } = new();

    /// <summary>
    /// 浅拷贝。调用方拿到的必须是独立实例：设置页改了但还没保存时，
    /// 不能让其它持有旧实例的地方提前看到半成品。
    /// </summary>
    public AppSettings Clone() => new()
    {
        Backdrop = Backdrop,
        Theme = Theme,
        Topmost = Topmost,
        MinimizeToTrayOnClose = MinimizeToTrayOnClose,
        RestoreGeometry = RestoreGeometry,
        HighPriorityStartup = HighPriorityStartup,
        Width = Width,
        Height = Height,
        X = X,
        Y = Y,
        ClassIsland = new Dictionary<string, string>(ClassIsland),
    };
}

internal static class AppSettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    /// <summary>
    /// 设置文件优先写 ExusiAI 用户数据目录；受限环境（沙箱、服务账户、受控文件夹）下该目录
    /// 不可写时退化到系统临时目录。读取按写入时间取最新一份，避免两份设置互相覆盖。
    /// </summary>
    public static IReadOnlyList<string> Directories
    {
        get
        {
            var paths = new AppPaths();
            var primary = paths.UserDataDirectory;
            var fallback = DataRootFallback.GetDirectory(paths);
            return string.Equals(primary, fallback, StringComparison.OrdinalIgnoreCase)
                ? new[] { primary }
                : new[] { primary, fallback };
        }
    }

    public static string? LoadedFrom { get; private set; }

    /// <summary>当前进程设置来自临时回退副本；界面必须如实提示，且写入它绝不能清理主目录的唯一副本。</summary>
    public static bool IsUsingFallback => LoadedFrom is not null
        && !string.Equals(Path.GetFullPath(LoadedFrom), Path.GetFullPath(PrimaryPath()), StringComparison.OrdinalIgnoreCase);

    private static readonly object gate = new();
    private static AppSettings? current;
    private static bool dirty;

    /// <summary>已序列化但尚未落盘的最新快照。由调用方线程生成，计时器只负责写盘。</summary>
    private static string? pendingJson;
    private static System.Threading.Timer? writeTimer;

    /// <summary>
    /// 全局唯一实例。旧实现每次调用都重新读盘，多个持有者各自拿到一份副本，
    /// 后保存的一方会把别人的改动整体覆盖掉（插件禁用名单就这样被回滚过）。
    /// </summary>
    public static AppSettings Load()
    {
        lock (gate)
        {
            return current ??= LoadCore();
        }
    }

    private static AppSettings LoadCore()
    {
        CleanupStaleTemps();
        var candidates = new List<FileInfo>();
        foreach (var directory in Directories)
        {
            try
            {
                var path = Path.Combine(directory, "settings.json");
                if (File.Exists(path))
                {
                    candidates.Add(new FileInfo(path));
                }
            }
            catch (Exception exception)
            {
                TryWriteDiagnostic(exception);
            }
        }

        foreach (var candidate in candidates.OrderByDescending(file => file.LastWriteTimeUtc))
        {
            try
            {
                var result = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(candidate.FullName));
                if (result is null)
                {
                    continue;
                }

                LoadedFrom = candidate.FullName;
                // 读到的是旧副本时顺手迁移；主目录不可写就保持原样，下次仍能读到。
                if (!string.Equals(candidate.FullName, PrimaryPath(), StringComparison.OrdinalIgnoreCase))
                {
                    SaveNow(result);
                }

                return result;
            }
            catch (Exception exception)
            {
                TryWriteDiagnostic(exception);
            }
        }

        return new AppSettings();
    }

    /// <summary>立即落盘。窗口几何、插件启停这类必须可靠保存的状态用它。</summary>
    public static void Save(AppSettings settings) => _ = TrySave(settings, out _);

    /// <summary>与 <see cref="Save"/> 相同，但把写入失败交给调用方决定是否继续退出。</summary>
    public static bool TrySave(AppSettings settings, out string? error)
    {
        // 序列化必须在调用方（UI）线程完成：settings 是被 UI 线程直接修改的可变对象，
        // 若留给锁内的后台计时器去序列化，就会与 UI 线程的字段/字典写入并发——
        // 轻则写出半新半旧的快照，重则 Dictionary 并发枚举抛异常，异常逃出计时器回调
        // 就变成线程池未处理异常，直接终止进程。
        if (!TrySerialize(settings, out var json, out error))
        {
            return false;
        }

        lock (gate)
        {
            current = settings;
            pendingJson = json;
            if (SaveJson(json, out error))
            {
                dirty = false;
                return true;
            }

            // 失败后保留脏位，下一次 Flush/关机保存还可重试，不再把失败当成功。
            dirty = true;
            return false;
        }
    }

    /// <summary>
    /// 防抖保存：拖滑块、连点开关时避免每次变更都写盘。
    /// 400ms 内多次调用只写最后一次，进程退出前必须调用 <see cref="Flush"/>。
    /// </summary>
    public static void SaveDebounced(AppSettings settings)
    {
        if (!TrySerialize(settings, out var json, out _))
        {
            return;
        }

        lock (gate)
        {
            current = settings;
            pendingJson = json;
            dirty = true;
            writeTimer ??= new System.Threading.Timer(_ => FlushSafely(), null, Timeout.Infinite, Timeout.Infinite);
            writeTimer.Change(400, Timeout.Infinite);
        }
    }

    /// <summary>把防抖中尚未落盘的改动立即写出；没有待写内容时是空操作。</summary>
    public static void Flush() => _ = TryFlush(out _);

    /// <summary>写出防抖改动并返回是否成功；没有待写内容返回 true。</summary>
    public static bool TryFlush(out string? error)
    {
        lock (gate)
        {
            if (!dirty || pendingJson is not { } json)
            {
                error = null;
                return true;
            }

            // 写成功才清脏位。以前是先清再写，一旦写盘失败脏位已经没了，这次改动
            // 就永远不会重试；若失败恰好发生在关机前的 Flush，就是"静默丢配置 + 报告干净退出"。
            if (SaveJson(json, out error))
            {
                dirty = false;
                return true;
            }

            return false;
        }
    }

    private static void FlushSafely()
    {
        // 计时器回调跑在线程池上，任何未捕获异常都会直接终止进程。
        try
        {
            Flush();
        }
        catch (Exception exception)
        {
            TryWriteDiagnostic(exception);
        }
    }

    private static bool TrySerialize(AppSettings settings, out string json, out string? error)
    {
        try
        {
            json = JsonSerializer.Serialize(settings, Options);
            error = null;
            return true;
        }
        catch (Exception exception)
        {
            // 序列化失败时保持旧文件不动，至少不会把可用配置覆盖成空对象。
            json = string.Empty;
            error = exception.Message;
            TryWriteDiagnostic(exception);
            return false;
        }
    }

    private static void SaveNow(AppSettings settings)
    {
        if (TrySerialize(settings, out var json, out _))
        {
            SaveJson(json, out _);
        }
    }

    private static bool SaveJson(string json, out string? error)
    {
        error = null;
        foreach (var directory in Directories)
        {
            var path = Path.Combine(directory, "settings.json");
            try
            {
                Directory.CreateDirectory(directory);
                // 先写临时文件再原子替换：直接写目标文件时进程若被强杀，
                // 会留下半截 JSON，下次启动反序列化失败就静默丢掉全部设置。
                // 临时名必须唯一：固定名在两份写入交错时会让后一次覆盖前一次的部分内容。
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, json);
                    File.Move(temporary, path, overwrite: true);
                }
                finally
                {
                    // 替换成功后临时文件已不存在；只有写入/替换失败时才需要收尾。
                    try
                    {
                        if (File.Exists(temporary))
                        {
                            File.Delete(temporary);
                        }
                    }
                    catch (Exception cleanupException)
                    {
                        TryWriteDiagnostic(cleanupException);
                    }
                }

                LoadedFrom = path;
                // 只有主目录真正写成功才迁移并清理临时回退；写回临时副本时不得删主目录里尚存的唯一持久设置。
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(PrimaryPath()), StringComparison.OrdinalIgnoreCase))
                    DeleteStaleCopies(path);
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                TryWriteDiagnostic(exception);
            }
        }

        error ??= "没有可写入的设置目录。";
        return false;
    }

    private static string PrimaryPath() => Path.Combine(Directories[0], "settings.json");

    /// <summary>
    /// 清理上次异常退出（强杀、断电）留下的临时文件。
    /// 新格式是 `settings.json.&lt;guid&gt;.tmp`，同时兼容旧版固定名 `settings.json.tmp`。
    /// </summary>
    private static void CleanupStaleTemps()
    {
        foreach (var directory in Directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (var stale in Directory.GetFiles(directory, "settings.json*.tmp"))
                {
                    try
                    {
                        // 仅清本应用命名且已过期的崩溃残留：不碰正在写入的临时文件或用户同名文件。
                        var name = Path.GetFileName(stale);
                        var suffix = name.Length > 18 && name.StartsWith("settings.json.", StringComparison.OrdinalIgnoreCase)
                            && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                            ? name.Substring("settings.json.".Length, name.Length - "settings.json.".Length - ".tmp".Length)
                            : string.Empty;
                        var owned = string.Equals(name, "settings.json.tmp", StringComparison.OrdinalIgnoreCase)
                            || (suffix.Length == 32 && suffix.All(Uri.IsHexDigit));
                        if (!owned) continue;
                        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(stale) < TimeSpan.FromDays(1)) continue;
                        File.Delete(stale);
                    }
                    catch (Exception exception)
                    {
                        TryWriteDiagnostic(exception);
                    }
                }
            }
            catch (Exception exception)
            {
                TryWriteDiagnostic(exception);
            }
        }
    }

    /// <summary>写入成功后清掉另一份旧副本，避免下次启动读到过期设置。</summary>
    private static void DeleteStaleCopies(string writtenPath)
    {
        foreach (var directory in Directories)
        {
            var path = Path.Combine(directory, "settings.json");
            if (string.Equals(path, writtenPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception exception)
            {
                TryWriteDiagnostic(exception);
            }
        }
    }

    private static void TryWriteDiagnostic(Exception exception)
    {
        var paths = new AppPaths();
        foreach (var directory in new[]
                 {
                     paths.LogsDirectory,
                     DataRootFallback.GetLogsDirectory(paths)
                 })
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, "settings-error.log"),
                    DateTimeOffset.Now + " " + exception.GetType().Name + ": " + exception.Message + Environment.NewLine);
                return;
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>仅测试隔离场景使用：清空进程内缓存，让下一次读取重新按环境变量选择数据根。</summary>
    internal static void ResetForTests()
    {
        lock (gate)
        {
            writeTimer?.Dispose();
            writeTimer = null;
            current = null;
            pendingJson = null;
            dirty = false;
            LoadedFrom = null;
        }
    }
}
