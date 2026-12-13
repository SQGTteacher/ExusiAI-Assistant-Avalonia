using System;
using System.IO;
using System.Linq;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 插件启用状态：保存在 ExusiAI 自己的设置文件（ClassIsland.DisabledPlugins），
/// 不写插件包目录——插件目录在受限环境下不可写，会导致开关静默失败。
/// </summary>
internal static class PluginState
{
    private const string DisabledKey = "DisabledPlugins";

    public static event Action<string, bool>? Changed;

    private static readonly Dictionary<string, bool> markerCache = new(StringComparer.OrdinalIgnoreCase);

    private static void InvalidateMarkerCache(string id)
    {
        lock (markerCache)
        {
            if (string.Equals(id, "*", StringComparison.Ordinal))
            {
                markerCache.Clear();
                return;
            }

            markerCache.Remove(id);
        }
    }

    public static string PackageDirectory(string id) => Path.Combine(new AppPaths().PackagesDirectory, id);

    public static bool IsEnabled(string id)
    {
        try
        {
            var settings = AppSettingsStore.Load();
            if (settings.ClassIsland.TryGetValue(DisabledKey, out var raw))
            {
                return !raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Any(entry => string.Equals(entry.Trim(), id, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception)
        {
        }

        // 设置里没有禁用名单时才会走到磁盘探测。插件数量固定、标记文件不会热更新，
        // 所以缓存一次即可：旧实现每次 IsEnabled 都做一次 File.Exists，而启动路径上
        // 它会被调用 4N 次（N = 插件数），白白在首帧前做了几十次文件系统查询。
        lock (markerCache)
        {
            if (markerCache.TryGetValue(id, out var cached))
            {
                return cached;
            }
        }

        var enabledByMarker = !File.Exists(Path.Combine(PackageDirectory(id), ".disabled"));
        lock (markerCache)
        {
            markerCache[id] = enabledByMarker;
        }

        return enabledByMarker;
    }

    public static void Forget(string id)
    {
        try
        {
            var settings = AppSettingsStore.Load();
            if (settings.ClassIsland.TryGetValue(DisabledKey, out var raw))
            {
                var list = (raw ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(entry => entry.Trim())
                    .Where(entry => entry.Length > 0 && !string.Equals(entry, id, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                settings.ClassIsland[DisabledKey] = string.Join(",", list);
                AppSettingsStore.Save(settings);
            }

            var marker = Path.Combine(PackageDirectory(id), ".disabled");
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }

            InvalidateMarkerCache(id);
        }
        catch (Exception)
        {
        }
    }

    public static void SetEnabled(string id, bool enabled)
    {
        try
        {
            var settings = AppSettingsStore.Load();
            settings.ClassIsland.TryGetValue(DisabledKey, out var raw);
            var list = (raw ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim())
                .Where(entry => entry.Length > 0)
                .ToList();
            list.RemoveAll(entry => string.Equals(entry, id, StringComparison.OrdinalIgnoreCase));
            if (!enabled)
            {
                list.Add(id);
            }

            settings.ClassIsland[DisabledKey] = string.Join(",", list);
            AppSettingsStore.Save(settings);
            InvalidateMarkerCache(id);
            Changed?.Invoke(id, enabled);
        }
        catch (Exception)
        {
        }
    }
}
