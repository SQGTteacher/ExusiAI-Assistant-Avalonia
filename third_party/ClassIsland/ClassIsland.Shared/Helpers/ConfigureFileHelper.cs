using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using ClassIsland.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClassIsland.Shared.Helpers;

/// <summary>
/// 配置文件工具集
/// </summary>
public class ConfigureFileHelper
{
    private static ILogger? _logger;

    private static ILogger? Logger
    {
        get
        {
#if NET8_0_OR_GREATER
            return _logger ??= IAppHost.Host?.Services.GetService<ILogger<ConfigureFileHelper>>();

#else
            return null;
#endif
        }
    }

    internal static JsonSerializerOptions SerializerOptions { get; set; } = new();

    private static Lazy<JsonSerializerOptions> WriteIndentedSerializerOptions { get; } =
        new(() => new JsonSerializerOptions(SerializerOptions)
        {
            WriteIndented = true
        });

    /// <summary>
    /// 配置在默认情况下，是否启用配置文件备份
    /// </summary>
    public static bool IsBackupEnabled { get; set; } = true;

    /// <summary>
    /// 加载配置文件时发生的错误
    /// </summary>
    public static ObservableCollection<ConfigError> Errors { get; } = [];

    static ConfigureFileHelper()
    {
        // 覆盖默认的 JsonSerializerOptions
        var field = typeof(JsonSerializerOptions)?.GetField("s_defaultOptions", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        field?.SetValue(null, SerializerOptions);
    }

    /// <summary>
    /// 加载配置文件，并自动创建备份。当加载失败时，将尝试加载备份的配置文件。如果希望在发生加载异常时自动捕获错误，请使用方法 <see cref="LoadConfig{T}"/>。
    /// </summary>
    /// <typeparam name="T">配置文件类型</typeparam>
    /// <param name="path">配置文件路径</param>
    /// <param name="backupEnabled">是否启用备份。如果没有填写此参数，将使用默认值。</param>
    /// <param name="isLoadingBackup">是否正在加载备份。如果是，在加载失败时将不会尝试加载备份。</param>
    /// <returns>加载的配置文件对象</returns>
    public static T LoadConfigUnWrapped<T>(string path, bool? backupEnabled = null, bool isLoadingBackup = false)
    {
        backupEnabled ??= IsBackupEnabled;
        Logger?.LogInformation("读取 JSON 文件：{}", path);
        var backupPath = path + ".bak";
        if (!File.Exists(path))
        {
            if (!isLoadingBackup && backupEnabled.Value && File.Exists(backupPath))
            {
                try
                {
                    Logger?.LogWarning("读取 JSON 文件 {} 不存在，尝试从备份恢复", path);
                    var recovered = LoadConfigUnWrapped<T>(backupPath, false, true);
                    try
                    {
                        using var repairLease = AcquireWriteLease(path);
                        AtomicFileWriter.WriteAllBytes(path, File.ReadAllBytes(backupPath), createBackup: false);
                    }
                    catch (ConfigWriteFrozenException ex)
                    {
                        // 冻结/整代提交期间读取仍可继续；自动修复明确延期，不把只读加载变成写入旁路。
                        Logger?.LogWarning(ex, "配置处于冻结期，延后把备份恢复回原路径 {}", path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger?.LogWarning(ex, "无法把备份恢复回原路径 {}", path);
                    }
                    return recovered;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException)
                {
                    Logger?.LogWarning(ex, "读取 JSON 文件 {} 的备份失败，忽略备份", path);
                }
            }

            var cfg = Activator.CreateInstance<T>();
            if (!isLoadingBackup)
                SaveConfig(path, cfg);
            return cfg;
        }

        try
        {
            var json = File.ReadAllText(path);
            var r = JsonSerializer.Deserialize<T>(json, SerializerOptions);
            if (r == null)
                return Activator.CreateInstance<T>();
            if (backupEnabled.Value)
            {
                try
                {
                    // 备份也经由临时文件原子替换，避免复制中途中断损坏上一份可读备份。
                    using var backupLease = AcquireWriteLease(path);
                    AtomicFileWriter.WriteAllBytes(backupPath, File.ReadAllBytes(path), createBackup: false);
                }
                catch (ConfigWriteFrozenException ex)
                {
                    Logger?.LogWarning(ex, "配置处于冻结期，跳过备份刷新但保留本次只读解析 {}", path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A locked or read-only backup must not discard a valid configuration.
                    Logger?.LogWarning(ex, "无法备份 JSON 文件 {}", path);
                }
            }
            return r;
        }
        catch (Exception ex)
        {
            if (!backupEnabled.Value || !File.Exists(backupPath))
                throw;
            Logger?.LogWarning(ex, "读取 JSON 文件 {} 失败，尝试加载备份", path);
            Errors.Add(new ConfigError(path, 0, false, ex));
            // 先校验备份可读，再原子恢复主档；备份也坏时向上抛出，由 LoadConfig 返回默认值，
            // 不把损坏的备份复制成新的主档。
            var backupBytes = File.ReadAllBytes(backupPath);
            var r = LoadConfigUnWrapped<T>(backupPath, false, true);
            try
            {
                using var repairLease = AcquireWriteLease(path);
                AtomicFileWriter.WriteAllBytes(path, backupBytes, createBackup: false);
            }
            catch (ConfigWriteFrozenException restoreFrozen)
            {
                Logger?.LogWarning(restoreFrozen, "配置处于冻结期，延后从有效备份修复主档 {}", path);
            }
            catch (Exception restoreException) when (restoreException is IOException or UnauthorizedAccessException)
            {
                Logger?.LogWarning(restoreException, "备份可读，但无法恢复回主档 {}", path);
            }
            return r;
        }
    }

    /// <summary>
    /// 加载配置文件，并自动创建备份。当加载失败时，将尝试加载备份的配置文件。如果备份文件也加载失败，会返回新的对象。如果希望在发生加载异常时不自动捕获错误，请使用方法 <see cref="LoadConfigUnWrapped{T}"/>。
    /// </summary>
    /// <typeparam name="T">配置文件类型</typeparam>
    /// <param name="path">配置文件路径</param>
    /// <param name="backupEnabled">是否启用备份。如果没有填写此参数，将使用默认值。</param>
    /// <param name="isLoadingBackup">是否正在加载备份。如果是，在加载失败时将不会尝试加载备份。</param>
    /// <returns>加载的配置文件对象</returns>
    public static T LoadConfig<T>(string path, bool? backupEnabled=null, bool isLoadingBackup=false)
    {
        try
        {
            return LoadConfigUnWrapped<T>(path, backupEnabled, isLoadingBackup);
        }
        catch (Exception e)
        {
            Logger?.LogError(e, "无法读取 JSON 文件 {}，已返回默认值", path);
            Errors.Add(new ConfigError(path, 1, true, e));
            return Activator.CreateInstance<T>();
        }
    }

    /// <summary>
    /// 保存配置文件，并自动创建备份
    /// </summary>
    /// <typeparam name="T">配置文件类型</typeparam>
    /// <param name="path">配置文件路径</param>
    /// <param name="o">要写入到配置的对象</param>
    public static void SaveConfig<T>(string path, T o)
    {
        SaveConfig(path, o, false);
    }

    /// <summary>
    /// 保存配置文件，并自动创建备份
    /// </summary>
    /// <typeparam name="T">配置文件类型</typeparam>
    /// <param name="path">配置文件路径</param>
    /// <param name="o">要写入到配置的对象</param>
    /// <param name="writeIndented">是否在保存时格式化 JSON</param>
    public static void SaveConfig<T>(string path, T o, bool writeIndented)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("配置文件路径不能为空。", nameof(path));
        var full = Path.GetFullPath(path);
        if (IsWriteFrozen(full))
            throw new ConfigWriteFrozenException(full);
        Logger?.LogInformation("写入 JSON 文件：{}", path);
        // 在保存时不对备份文件进行操作，以防止在保存时发生意外断电时，备份文件也受到损坏。
        var json = SerializeConfig(o, writeIndented);
        // 序列化可能较慢：取得写入许可时在同一把锁里再次检查冻结并登记在途计数，
        // 冻结方会等已登记写者全部完成后才放行整代提交，之后的保存则明确收到冻结异常。
        using var lease = AcquireWriteLease(full);
        AtomicFileWriter.WriteAllText(full, json, createBackup: true);
    }

    internal static string SerializeConfig<T>(T o, bool writeIndented = false)
    {
        var options = writeIndented ? WriteIndentedSerializerOptions.Value : SerializerOptions;
        return JsonSerializer.Serialize<T>(o, options);
    }

    internal static byte[] SerializeConfigToUtf8<T>(T o, bool writeIndented = false)
        => new UTF8Encoding(false).GetBytes(SerializeConfig(o, writeIndented));

    /// <summary>
    /// 复制配置对象
    /// </summary>
    /// <typeparam name="T">配置类型</typeparam>
    /// <param name="o">要复制的对象</param>
    /// <returns>复制后的对象副本</returns>
    public static T CopyObject<T>(T o)
    {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(o, SerializerOptions), SerializerOptions) ?? Activator.CreateInstance<T>();
    }

    /// <summary>
    /// 合并字典。将新的字典与基准字典比较，向要操作的字典中添加新字典与基准字典相较没有的元素，并删除要操作的字典中新字典与基准字典相比没有的元素。
    /// </summary>
    /// <typeparam name="TKey">字典键类型</typeparam>
    /// <typeparam name="TValue">字典值类型</typeparam>
    /// <param name="raw">要操作的字典</param>
    /// <param name="diffBase">合并基准字典</param>
    /// <param name="diffNew">新的字典</param>
    /// <returns></returns>
    public static IDictionary<TKey, TValue> MergeDictionary<TKey, TValue>(IDictionary<TKey, TValue> raw,
        IDictionary<TKey, TValue> diffBase, IDictionary<TKey, TValue> diffNew)
    {
        var rm = (from i in diffNew.Keys where !diffBase.Keys.Contains(i) select i).ToList();
        rm.ForEach(i => raw.Remove(i));
        foreach (var i in diffNew)
        {
            if (raw.ContainsKey(i.Key))
                raw[i.Key] = i.Value;
            else
                raw.Add(i);
        }

        return raw;
    }

    private static readonly object FreezeSync = new();
    private static readonly Dictionary<string, int> FrozenPaths = new(
        Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly Dictionary<string, int> InFlightWrites = new(
        Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly Dictionary<string, List<string>> CleanupWriteBlocks = new(
        Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// 冻结指定配置路径并等待已经取得写入许可的普通写者全部完成。冻结完成后这些路径上的 SaveConfig 会抛出
    /// <see cref="ConfigWriteFrozenException"/>（不再静默成功）；释放令牌后恢复可写。冻结可重入，供嵌套的整代提交共享。
    /// </summary>
    internal static IDisposable FreezeWrites(IEnumerable<string> paths)
    {
        var keys = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            keys.Add(Path.GetFullPath(path));
        }
        lock (FreezeSync)
        {
            foreach (var full in keys)
            {
                FrozenPaths.TryGetValue(full, out var count);
                FrozenPaths[full] = count + 1;
            }

            while (true)
            {
                var busy = false;
                foreach (var full in keys)
                {
                    if (InFlightWrites.TryGetValue(full, out var inFlight) && inFlight > 0)
                    {
                        busy = true;
                        break;
                    }
                }
                if (!busy)
                    break;
                Monitor.Wait(FreezeSync);
            }
        }
        return new WriteFreezeToken(keys);
    }

    /// <summary>
    /// 异步取得同一组写冻结许可：先登记冻结以阻止新写者，再让出线程等待已准入写者计数归零。
    /// 取消会撤销本次登记的冻结计数；不会中断已经开始落盘的写者。调用方成功后负责释放返回令牌。
    /// </summary>
    internal static async Task<IDisposable> FreezeWritesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        var keys = new List<string>();
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path)) keys.Add(Path.GetFullPath(path));
        }
        lock (FreezeSync)
        {
            foreach (var full in keys)
            {
                FrozenPaths.TryGetValue(full, out var count);
                FrozenPaths[full] = count + 1;
            }
        }
        var token = new WriteFreezeToken(keys);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (FreezeSync)
                {
                    var busy = keys.Any(full => InFlightWrites.TryGetValue(full, out var inFlight) && inFlight > 0);
                    if (!busy) return token;
                }
                // 与同步 Monitor.Wait 共用同一 FrozenPaths/InFlightWrites/PulseAll 状态；异步路径不占线程也不持锁等待。
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    private static WriteLease AcquireWriteLease(string fullPath)
    {
        lock (FreezeSync)
        {
            if (FrozenPaths.TryGetValue(fullPath, out var depth) && depth > 0)
                throw new ConfigWriteFrozenException(fullPath);
            InFlightWrites.TryGetValue(fullPath, out var count);
            InFlightWrites[fullPath] = count + 1;
        }
        return new WriteLease(fullPath);
    }

    /// <summary>已提交但日志/事务目录未清理时保持目标写入屏障，普通保存及读取自修复都不得制造下一次恢复不认识的第三版本。</summary>
    internal static void HoldCleanupWriteBarrier(string owner, IEnumerable<string> paths)
    {
        var keys = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath)
            .Distinct(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
        lock (FreezeSync)
        {
            if (CleanupWriteBlocks.ContainsKey(owner))
                return;
            CleanupWriteBlocks[owner] = keys;
            foreach (var full in keys)
            {
                FrozenPaths.TryGetValue(full, out var count);
                FrozenPaths[full] = count + 1;
            }
        }
    }

    internal static void ReleaseCleanupWriteBarrier(string owner)
    {
        lock (FreezeSync)
        {
            // net472 的 Dictionary 没有 Remove(key, out value)；同处 FreezeSync 锁内先取后删语义一致。
            if (!CleanupWriteBlocks.TryGetValue(owner, out var keys))
                return;
            CleanupWriteBlocks.Remove(owner);
            foreach (var full in keys)
            {
                if (!FrozenPaths.TryGetValue(full, out var count))
                    continue;
                if (count <= 1) FrozenPaths.Remove(full); else FrozenPaths[full] = count - 1;
            }
            Monitor.PulseAll(FreezeSync);
        }
    }

    /// <summary>配置写入正处于整代提交冻结期：本次保存未执行，调用方不得当作已保存。</summary>
    public sealed class ConfigWriteFrozenException : InvalidOperationException
    {
        /// <summary>创建因整代提交冻结而拒绝本次写入的异常。</summary>
        /// <param name="path">被冻结的配置路径；异常消息只用于诊断，不表示保存成功。</param>
        public ConfigWriteFrozenException(string path)
            : base("配置写入已冻结（正在整代提交/切换），本次修改未保存：" + path)
        {
            ConfigPath = path;
        }

        /// <summary>被冻结、本次未写入的配置完整路径。</summary>
        public string ConfigPath { get; }
    }

    private sealed class WriteLease : IDisposable
    {
        private string? _fullPath;

        internal WriteLease(string fullPath) => _fullPath = fullPath;

        public void Dispose()
        {
            var full = Interlocked.Exchange(ref _fullPath, null);
            if (full is null)
                return;
            lock (FreezeSync)
            {
                if (InFlightWrites.TryGetValue(full, out var count))
                {
                    if (count <= 1)
                        InFlightWrites.Remove(full);
                    else
                        InFlightWrites[full] = count - 1;
                }
                Monitor.PulseAll(FreezeSync);
            }
        }
    }

    internal static bool IsWriteFrozen(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return false;
        }
        lock (FreezeSync)
        {
            return FrozenPaths.ContainsKey(full);
        }
    }

    private sealed class WriteFreezeToken : IDisposable
    {
        private List<string>? _keys;

        internal WriteFreezeToken(List<string> keys) => _keys = keys;

        public void Dispose()
        {
            var keys = Interlocked.Exchange(ref _keys, null);
            if (keys is null)
                return;
            lock (FreezeSync)
            {
                foreach (var key in keys)
                {
                    if (!FrozenPaths.TryGetValue(key, out var count))
                        continue;
                    if (count <= 1)
                        FrozenPaths.Remove(key);
                    else
                        FrozenPaths[key] = count - 1;
                }
                Monitor.PulseAll(FreezeSync);
            }
        }
    }
}
