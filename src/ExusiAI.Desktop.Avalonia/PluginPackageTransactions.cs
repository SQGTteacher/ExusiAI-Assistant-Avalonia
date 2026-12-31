using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;
using ExusiAI.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

internal sealed record PluginToggleResult(bool Success, bool Enabled, string? FailureMessage);

internal sealed record InstalledPluginInfo(string RootPath, string DisplayName, string Version);

internal sealed record PluginImportResult(bool Success, bool Canceled, string? PackageId, string DisplayName, string Version, bool Replaced, string Message);

internal sealed record PluginUninstallResult(bool Success, string Message);

internal sealed record PluginExportResult(bool Success, string Message);

/// <summary>
/// 插件管理页的事务门面：把所有会改 packages 根目录或运行时状态的操作放进同一把 gate，
/// 磁盘切换委托给 <see cref="PluginPackageStore"/>（根外 staging/journal、原子改名、可回滚）。
/// 它不依赖窗口；调用者负责先弹出文件选择框和确认框。
/// </summary>
internal sealed class PluginPackageTransactions
{
    internal static PluginPackageTransactions Current { get; } = new();

    private const string TransactionDirectoryName = "plugin-txn";
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly PluginPackageStore store = new();
    /// <summary>本会话内已替换/导入或卸载中断后运行时槽被移除的包：重启前运行时不会加载新版本。</summary>
    private readonly HashSet<string> awaitingRestart = new(StringComparer.OrdinalIgnoreCase);

    private static string PackagesRoot => new AppPaths().PackagesDirectory;

    private static string TransactionRoot => Path.Combine(new AppPaths().UserDataDirectory, TransactionDirectoryName);

    /// <summary>
    /// 启动恢复公开入口。应在 App.OnFrameworkInitializationCompleted 中、
    /// 首次 PackageDiscoveryService.DiscoverAsync(paths.PackagesDirectory) 之前调用：
    /// <c>PluginPackageTransactions.RecoverInterrupted(paths, logger);</c>
    /// 不抛异常；失败项写入返回报告并记录警告，未决目录一律保留。
    /// </summary>
    internal static PackageRecoveryReport RecoverInterrupted(AppPaths paths, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        PackageRecoveryReport report;
        try
        {
            var transactionRoot = Path.Combine(paths.UserDataDirectory, TransactionDirectoryName);
            report = new PluginPackageStore().Recover(paths.PackagesDirectory, transactionRoot);
        }
        catch (Exception exception)
        {
            report = new PackageRecoveryReport();
            report.Errors.Add("启动插件目录恢复失败：" + exception.Message);
        }

        if (logger is not null)
        {
            foreach (var error in report.Errors)
                logger.LogWarning("Plugin package recovery: {Message}", error);
            foreach (var action in report.Recovered.Concat(report.RolledBack).Concat(report.Cleaned).Concat(report.Quarantined).Concat(report.DeferredForOtherHost))
                logger.LogInformation("Plugin package recovery: {Message}", action);
        }

        return report;
    }

    internal async Task<PluginToggleResult> SetEnabledAsync(string packageId, bool enabled)
    {
        await gate.WaitAsync().ConfigureAwait(true);
        try
        {
            var runtime = App.Runtime;
            if (runtime is null)
                return new(false, !enabled, "插件运行时尚未就绪，请稍后再试。");
            if (enabled && awaitingRestart.Contains(packageId))
                return new(false, false, "插件状态已变更（或已停止），需重启宿主后才能启用。");
            try
            {
                await runtime.SetEnabledAsync(packageId, enabled).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                return new(false, !enabled, "切换失败：" + exception.Message);
            }

            var after = FindEntry(runtime, packageId);
            if (enabled)
            {
                if (after?.State == PackageState.Running)
                {
                    PluginState.SetEnabled(packageId, true);
                    awaitingRestart.Remove(packageId);
                    return new(true, true, null);
                }

                PluginState.SetEnabled(packageId, false);
                return new(false, false, "启用失败，已保持禁用。" + (after?.FailureMessage is { Length: > 0 } message ? "原因：" + message : string.Empty));
            }

            PluginState.SetEnabled(packageId, false);
            return new(true, false, null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 导入或替换。先在根外暂存并完整校验；已安装同 ID 时通过 confirmReplace 让用户确认版本替换。
    /// 确认后先把运行时完整停到可安全释放文件的 Disabled/Failed（不可暂停即移除槽），
    /// 停止失败时零磁盘改动；磁盘切换失败时旧目录由 store 回滚并恢复旧启用偏好。
    /// </summary>
    internal async Task<PluginImportResult> ImportAsync(
        string archivePath,
        Func<StagedPluginPackage, InstalledPluginInfo?, Task<bool>> confirmReplace,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        StagedPluginPackage? staged = null;
        try
        {
            var paths = new AppPaths();
            var packagesRoot = paths.PackagesDirectory;
            var transactionRoot = Path.Combine(paths.UserDataDirectory, TransactionDirectoryName);
            try
            {
                staged = await Task.Run(() => store.Stage(archivePath, packagesRoot, transactionRoot, cancellationToken), cancellationToken).ConfigureAwait(true);
            }
            catch (PackageTransactionException exception)
            {
                return Failure("导入失败：" + exception.Message);
            }

            var id = staged.Id;
            var displayName = staged.DisplayName;
            var version = staged.Version;
            var runtime = App.Runtime;
            if (runtime is null)
                return Failure("导入失败：插件运行时尚未就绪，请稍后再试。");

            var entry = FindEntry(runtime, id);
            var existingRoot = ResolveExistingRoot(runtime, entry, packagesRoot, id);
            if (existingRoot is null && entry is not null)
                return Failure("导入失败：运行时仍持有该插件，但磁盘目录已不存在；请重启宿主后重试。");

            if (existingRoot is not null)
            {
                if (entry is null && !awaitingRestart.Contains(id))
                    return Failure("导入失败：插件运行时尚未完成加载该插件，请稍后再试（未修改磁盘）。");
                var existing = ReadInstalledInfo(existingRoot, id);
                bool confirmed;
                try
                {
                    confirmed = await confirmReplace(staged, existing).ConfigureAwait(true);
                }
                catch
                {
                    store.Discard(staged);
                    staged = null;
                    throw;
                }

                if (!confirmed)
                {
                    store.Discard(staged);
                    staged = null;
                    return new(false, true, null, displayName, version, false, "已取消导入，未修改任何插件。");
                }

                // 确认框期间运行时的实时状态可能已变化：重新读取槽后再停止。
                entry = FindEntry(runtime, id);
                if (entry is null && !awaitingRestart.Contains(id))
                    return Failure("导入失败：插件运行时状态已变化，请稍后重试（未修改磁盘）。");
            }
            else
            {
                // 新包：先借一次对不存在 ID 的调用等待启动发现/启动阶段越过运行时 gate。
                try
                {
                    await runtime.SetEnabledAsync(id, false).ConfigureAwait(true);
                }
                catch (KeyNotFoundException)
                {
                }
                catch (Exception exception)
                {
                    return Failure("导入失败：插件运行时尚未就绪：" + exception.Message);
                }

                if (FindEntry(runtime, id) is not null)
                    return Failure("导入失败：运行时状态发生变化，请重试导入（未修改磁盘）。");
            }

            var replaced = existingRoot is not null;
            var oldPreference = replaced && PluginState.IsEnabled(id);
            var removedSlot = false;
            if (entry is not null)
            {
                var stop = await StopForMutationAsync(runtime, entry).ConfigureAwait(true);
                if (!stop.Success)
                    return Failure("替换未开始：" + stop.Message + " 旧版本目录未改动。");
                removedSlot = stop.RemovedSlot;
            }

            PackageInstallReceipt receipt;
            try
            {
                receipt = await Task.Run(
                    () => store.CommitInstall(staged, packagesRoot, transactionRoot, existingRoot, cancellationToken),
                    cancellationToken).ConfigureAwait(true);
                staged = null;
            }
            catch (OperationCanceledException)
            {
                RestorePreferenceAfterFailure(id, replaced, oldPreference, removedSlot, runtime);
                throw;
            }
            catch (PackageTransactionException exception)
            {
                RestorePreferenceAfterFailure(id, replaced, oldPreference, removedSlot, runtime);
                var suffix = replaced ? (removedSlot ? " 旧版本目录已恢复，但运行时需重启后才重新加载。" : " 旧版本目录保持完整。") : " 未安装新插件。";
                return Failure("导入失败：" + exception.Message + suffix);
            }
            catch (Exception exception)
            {
                RestorePreferenceAfterFailure(id, replaced, oldPreference, removedSlot, runtime);
                return Failure("导入失败：" + exception.Message + " 旧版本目录保持完整。");
            }

            // 新版本进入 packages 后，旧清单/旧实例的运行时槽必须消失，直到重启重新发现新版本。
            if (FindEntry(runtime, id) is not null)
            {
                try
                {
                    await runtime.RemoveAsync(id).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    App.Logger?.LogWarning(exception, "Could not remove stale runtime slot for {PackageId} after package commit.", id);
                }
            }

            if (replaced)
                PluginState.SetEnabled(id, oldPreference);
            awaitingRestart.Add(id);
            var cleanup = receipt.CleanupPending ? "（旧版本备份清理将在下次启动继续，不影响使用）" : string.Empty;
            return replaced
                ? new(true, false, id, displayName, version, true, "已用 " + displayName + " " + version + " 替换旧版本" + cleanup + "。旧版本已停止，重启 ExusiAI 后加载新版本。")
                : new(true, false, id, displayName, version, false, "已导入 " + displayName + " " + version + "。重启 ExusiAI 后该插件才会被加载。");
        }
        catch (OperationCanceledException)
        {
            return new(false, true, null, string.Empty, string.Empty, false, "已取消导入，未修改任何插件。");
        }
        finally
        {
            if (staged is not null)
                store.Discard(staged);
            gate.Release();
        }

        PluginImportResult Failure(string message) => new(false, false, null, string.Empty, string.Empty, false, message);
    }

    /// <summary>卸载：先确认调用方已拿到用户同意；先完整停止，再把目录原子改名为根外回收站并清理。</summary>
    internal async Task<PluginUninstallResult> UninstallAsync(string packageId, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var paths = new AppPaths();
            var packagesRoot = paths.PackagesDirectory;
            var transactionRoot = Path.Combine(paths.UserDataDirectory, TransactionDirectoryName);
            var runtime = App.Runtime;
            if (runtime is null)
                return new(false, "卸载失败：插件运行时尚未就绪，请稍后再试。");

            var entry = FindEntry(runtime, packageId);
            var existingRoot = ResolveExistingRoot(runtime, entry, packagesRoot, packageId);
            if (entry is null && existingRoot is not null && !awaitingRestart.Contains(packageId))
            {
                // 等待仍在启动中的运行时越过 gate；若它其实已经加载了该插件，这里会将其禁用。
                try
                {
                    await runtime.SetEnabledAsync(packageId, false).ConfigureAwait(true);
                }
                catch (KeyNotFoundException)
                {
                }
                catch (Exception exception)
                {
                    return new(false, "卸载失败：插件运行时尚未就绪：" + exception.Message);
                }

                entry = FindEntry(runtime, packageId);
                if (entry is not null)
                    existingRoot = ResolveExistingRoot(runtime, entry, packagesRoot, packageId);
            }

            if (existingRoot is null && entry is not null)
                return new(false, "卸载失败：运行时仍持有该插件但目录不存在，请重启宿主后重试。");

            var removedSlot = false;
            if (entry is not null)
            {
                var stop = await StopForMutationAsync(runtime, entry).ConfigureAwait(true);
                if (!stop.Success)
                    return new(false, "卸载未开始：" + stop.Message + " 插件目录保持完整。");
                removedSlot = stop.RemovedSlot;
            }

            if (existingRoot is null)
            {
                PluginState.Forget(packageId);
                awaitingRestart.Remove(packageId);
                return new(true, "插件目录已不存在，已清理启用偏好记录。");
            }

            try
            {
                var receipt = await Task.Run(
                    () => store.Uninstall(packageId, existingRoot, packagesRoot, transactionRoot, cancellationToken),
                    cancellationToken).ConfigureAwait(true);
                if (FindEntry(runtime, packageId) is not null)
                {
                    try
                    {
                        await runtime.RemoveAsync(packageId).ConfigureAwait(true);
                    }
                    catch (Exception exception)
                    {
                        App.Logger?.LogWarning(exception, "Could not remove runtime slot for uninstalled package {PackageId}.", packageId);
                    }
                }

                PluginState.Forget(packageId);
                awaitingRestart.Remove(packageId);
                return new(true, receipt.CleanupPending
                    ? "已卸载插件，目录已移出插件根；旧目录回收将在下次启动继续。"
                    : "已卸载插件，插件目录已删除。");
            }
            catch (PackageTransactionException exception)
            {
                PluginState.SetEnabled(packageId, false);
                if (removedSlot || FindEntry(runtime, packageId) is null)
                    awaitingRestart.Add(packageId);
                var pending = removedSlot || FindEntry(runtime, packageId) is null
                    ? " 运行时已停止该插件，重启宿主后可重试卸载或重新启用。"
                    : " 运行时状态为已停止/禁用，未修改旧版文件。";
                return new(false, "卸载未完成：" + exception.Message + " 插件目录保持完整并已标记为禁用。" + pending);
            }
            catch (OperationCanceledException)
            {
                PluginState.SetEnabled(packageId, false);
                if (removedSlot || FindEntry(runtime, packageId) is null)
                    awaitingRestart.Add(packageId);
                return new(false, "卸载已取消；插件已停止并保持禁用，目录未改动。");
            }
            catch (Exception exception)
            {
                PluginState.SetEnabled(packageId, false);
                if (removedSlot || FindEntry(runtime, packageId) is null)
                    awaitingRestart.Add(packageId);
                return new(false, "卸载失败：" + exception.Message + " 插件已禁用；若目录仍在请重启后重试。");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<PluginExportResult> ExportAsync(string packageId, string destinationPath, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var packagesRoot = PackagesRoot;
            var entry = App.Runtime is { } runtime ? FindEntry(runtime, packageId) : null;
            var source = entry is not null && Directory.Exists(entry.Package.RootPath)
                ? entry.Package.RootPath
                : LocateInstalledRoot(packagesRoot, packageId);
            if (source is null || !Directory.Exists(source))
                return new(false, "导出失败：插件目录不存在。");
            try
            {
                var receipt = await Task.Run(() => store.Export(source, destinationPath, cancellationToken), cancellationToken).ConfigureAwait(true);
                return new(true, "已导出 " + Path.GetFileName(receipt.DestinationPath) + "。");
            }
            catch (PackageTransactionException exception)
            {
                return new(false, "导出失败：" + exception.Message);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void RestorePreferenceAfterFailure(string packageId, bool replaced, bool oldPreference, bool removedSlot, ExtensionRuntime runtime)
    {
        if (!replaced)
            return;
        PluginState.SetEnabled(packageId, oldPreference);
        if (removedSlot || FindEntry(runtime, packageId) is null)
            awaitingRestart.Add(packageId);
    }

    /// <summary>返回后插件已不在运行/持有程序集的 Suspend 状态；失败时尚未触碰磁盘。</summary>
    private static async Task<StopOutcome> StopForMutationAsync(ExtensionRuntime runtime, ExtensionRuntimeEntry entry)
    {
        var packageId = entry.Package.Manifest.Id;
        try
        {
            if (entry.State == PackageState.Running && entry.Instance is not null and not ISuspendablePlugin)
            {
                // 非 suspendable：Disabled 会走 StopAsync+Dispose+卸载 ALC，槽保留 Disabled，失败后无需重启即可重试。
                await runtime.SetEnabledAsync(packageId, false).ConfigureAwait(true);
                var after = FindEntry(runtime, packageId);
                if (after is null)
                    return new(true, true, string.Empty);
                if (after.State is PackageState.Disabled or PackageState.Failed && after.Instance is null)
                    return new(true, false, string.Empty);
                return new(false, false, "插件未能进入可安全释放文件的状态（当前 " + after.State + "）。");
            }

            // suspendable（Disabled 仍可能持有 SuspendedInstance）或已 Disabled/Failed：RemoveAsync 会完整停止并移除槽。
            await runtime.RemoveAsync(packageId).ConfigureAwait(true);
            if (FindEntry(runtime, packageId) is not null)
                return new(false, false, "无法确认插件已停止。");
            return new(true, true, string.Empty);
        }
        catch (Exception exception)
        {
            return new(false, false, "停止插件失败：" + exception.Message + "。");
        }
    }

    private static ExtensionRuntimeEntry? FindEntry(ExtensionRuntime runtime, string packageId) =>
        runtime.Entries.FirstOrDefault(entry => string.Equals(entry.Package.Manifest.Id, packageId, StringComparison.OrdinalIgnoreCase));

    private static string? ResolveExistingRoot(ExtensionRuntime runtime, ExtensionRuntimeEntry? entry, string packagesRoot, string packageId)
    {
        if (entry is not null && Directory.Exists(entry.Package.RootPath))
            return Path.GetFullPath(entry.Package.RootPath);
        return LocateInstalledRoot(packagesRoot, packageId);
    }

    /// <summary>既有包可能不在规范目录 packages/&lt;id&gt; 下：先查规范路径，再按清单 id 扫描直接子目录。</summary>
    private static string? LocateInstalledRoot(string packagesRoot, string packageId)
    {
        var canonical = Path.Combine(packagesRoot, packageId);
        if (Directory.Exists(canonical))
            return canonical;
        try
        {
            foreach (var directory in Directory.GetDirectories(packagesRoot))
            {
                var name = Path.GetFileName(directory);
                if (name.Contains(".staging-", StringComparison.OrdinalIgnoreCase))
                    continue;
                var manifest = Path.Combine(directory, "package.json");
                if (!File.Exists(manifest))
                    continue;
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                    if (document.RootElement.TryGetProperty("id", out var idElement)
                        && idElement.ValueKind == JsonValueKind.String
                        && string.Equals(idElement.GetString(), packageId, StringComparison.OrdinalIgnoreCase))
                    {
                        return directory;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static InstalledPluginInfo ReadInstalledInfo(string rootPath, string fallbackId)
    {
        try
        {
            var manifest = new ManifestParser().Parse(Path.Combine(rootPath, "package.json"));
            return new(rootPath, string.IsNullOrWhiteSpace(manifest.DisplayName) ? fallbackId : manifest.DisplayName, manifest.Version);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            return new(rootPath, fallbackId, "?");
        }
    }

    private sealed record StopOutcome(bool Success, bool RemovedSlot, string Message);
}
