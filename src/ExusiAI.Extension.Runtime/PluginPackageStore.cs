using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExusiAI.Extension.Abstractions;

namespace ExusiAI.Extension.Runtime;

/// <summary>插件包事务的结构化错误码；界面据此区分无清单、校验、兼容性、占用和权限失败。</summary>
public enum PackageTransactionError
{
    None,
    ArchiveNotFound,
    InvalidArchive,
    MissingManifest,
    AmbiguousManifest,
    InvalidManifest,
    HostIncompatible,
    MissingEntryAssembly,
    AlreadyInstalled,
    NotFound,
    Locked,
    AccessDenied,
    InsufficientSpace,
    IoFailure,
    InvalidState,
}

public sealed class PackageTransactionException : Exception
{
    public PackageTransactionError Code { get; }

    public PackageTransactionException(PackageTransactionError code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }
}

/// <summary>已经从压缩包解出并通过完整清单校验、但尚未触碰 packages 根目录的候选包。</summary>
public sealed record StagedPluginPackage(
    string Id,
    string DisplayName,
    string Version,
    PackageManifest Manifest,
    string StagingDirectory,
    string WorkspaceDirectory,
    string ArchivePath);

public sealed record PackageInstallReceipt(string PackageId, string InstallPath, bool Replaced, bool CleanupPending);

public sealed record PackageUninstallReceipt(string PackageId, string OriginalPath, string TrashPath, bool CleanupPending);

public sealed record PackageExportReceipt(string SourcePath, string DestinationPath, long Bytes);

public sealed record PackageRecoveryReport
{
    public List<string> Recovered { get; } = [];
    public List<string> RolledBack { get; } = [];
    public List<string> Cleaned { get; } = [];
    public List<string> Quarantined { get; } = [];
    /// <summary>结构完整但当前宿主版本范围不兼容的遗留暂存：原位留给兼容宿主恢复，不移动、不加载、不算未决错误。</summary>
    public List<string> DeferredForOtherHost { get; } = [];
    public List<string> Errors { get; } = [];
    public bool HasErrors => Errors.Count > 0;
    /// <summary>恢复未解决的包 ID：宿主启动发现时必须把这些包留在隔离状态，不得自动加载；其他包照常启动。</summary>
    public HashSet<string> UnresolvedPackageIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>恢复未解决的正式目录（只读隔离，不移动/不删除现场）。</summary>
    public HashSet<string> UnresolvedRoots { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>仅供测试注入故障的目录/文件操作钩子；默认就是真实原子改名。</summary>
internal sealed class PluginPackageStoreHooks
{
    public Action<string, string> MoveDirectory { get; set; } = (source, destination) => Directory.Move(source, destination);

    public Action<string, string> MoveFileOverwrite { get; set; } = (source, destination) => File.Move(source, destination, overwrite: true);
}

/// <summary>
/// 宿主插件包的导入/替换/导出/卸载事务核心（不依赖 UI 或宿主偏好）。
/// 所有 staging、备份、回收站与 journal 都在 packages 根目录之外、与 packages 同卷；
/// packages 根目录里永远只做原子改名，不递归删除唯一可用的旧包。
/// </summary>
public sealed class PluginPackageStore
{
    public const int MaximumEntries = 4096;
    public const long MaximumExpandedBytes = 512L * 1024 * 1024;
    private const string JournalFileName = "journal.json";

    private static readonly char[] RelativeSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    private static readonly JsonSerializerOptions JournalJson = new() { WriteIndented = false };
    private readonly ManifestParser parser;
    private readonly ManifestValidator validator;
    private readonly PluginPackageStoreHooks hooks;

    public PluginPackageStore(ManifestParser? parser = null, ManifestValidator? validator = null)
        : this(parser, validator, null)
    {
    }

    internal PluginPackageStore(ManifestParser? parser, ManifestValidator? validator, PluginPackageStoreHooks? hooks)
    {
        this.parser = parser ?? new ManifestParser();
        this.validator = validator ?? new ManifestValidator();
        this.hooks = hooks ?? new PluginPackageStoreHooks();
    }

    /// <summary>只读取并解压到事务根目录内的唯一工作区，不修改 packages 根目录。</summary>
    public StagedPluginPackage Stage(string archivePath, string packagesRoot, string transactionRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagesRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionRoot);
        var archiveFull = Path.GetFullPath(archivePath);
        if (!File.Exists(archiveFull))
            throw new PackageTransactionException(PackageTransactionError.ArchiveNotFound, "插件压缩包不存在。");

        var packagesFull = FullDirectory(packagesRoot);
        var transactionFull = FullDirectory(transactionRoot);
        if (IsSameOrInside(transactionFull, packagesFull))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件事务目录不能位于 packages 目录内。");
        if (!string.Equals(Path.GetPathRoot(transactionFull), Path.GetPathRoot(packagesFull), StringComparison.OrdinalIgnoreCase))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件事务目录必须与 packages 目录位于同一磁盘卷，才能原子切换目录。");

        string workspace;
        try
        {
            Directory.CreateDirectory(transactionFull);
            workspace = Path.Combine(transactionFull, "stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw MapIo(exception, "无法创建插件暂存目录。");
        }

        try
        {
            ExtractArchive(archiveFull, workspace, cancellationToken);
            string manifestPath;
            try
            {
                manifestPath = LocateManifest(workspace);
            }
            catch (PackageTransactionException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw MapIo(exception, "无法枚举解压后的插件文件。");
            }

            var packageRoot = Path.GetDirectoryName(manifestPath)!;
            PackageManifest manifest;
            try
            {
                manifest = parser.Parse(manifestPath);
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
            {
                throw new PackageTransactionException(PackageTransactionError.InvalidManifest, "插件清单 package.json 无法解析：" + exception.Message, exception);
            }

            var validation = validator.Validate(manifest, packageRoot);
            if (!validation.IsValid)
            {
                var incompatible = validation.Errors.Any(error => string.Equals(error.Code, "host-incompatible", StringComparison.Ordinal));
                var details = string.Join("；", validation.Errors.Select(error => error.Message));
                throw new PackageTransactionException(
                    incompatible ? PackageTransactionError.HostIncompatible : PackageTransactionError.InvalidManifest,
                    (incompatible ? "插件与当前宿主版本不兼容：" : "插件清单校验失败：") + details);
            }

            if (manifest.Type == PackageType.Plugin)
            {
                var entry = manifest.EntryPoint;
                if (entry is null
                    || !PackagePathResolver.TryResolve(packageRoot, entry.Assembly, out var assemblyPath)
                    || !File.Exists(assemblyPath))
                {
                    throw new PackageTransactionException(PackageTransactionError.MissingEntryAssembly, "插件包缺少清单声明的入口程序集：" + (entry?.Assembly ?? "package.json 未声明 entryPoint"));
                }
            }

            return new StagedPluginPackage(manifest.Id, manifest.DisplayName, manifest.Version, manifest, packageRoot, workspace, archiveFull);
        }
        catch (PackageTransactionException)
        {
            TryDeleteDirectory(workspace);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(workspace);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDeleteDirectory(workspace);
            throw MapIo(exception, "无法读取插件压缩包。");
        }
    }

    /// <summary>只清理事务根目录内属于该候选包的工作区；失败不抛异常。</summary>
    public void Discard(StagedPluginPackage staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        try
        {
            var workspace = FullDirectory(staged.WorkspaceDirectory);
            var name = Path.GetFileName(workspace);
            var parent = Path.GetDirectoryName(workspace)!;
            if (!name.StartsWith("stage-", StringComparison.OrdinalIgnoreCase))
                return;
            var staging = FullDirectory(staged.StagingDirectory);
            if (!IsSameOrInside(staging, workspace))
                return;
            // 工作区名以 stage- 开头，只可能是本类在事务根下创建的；不能误删 packages 根。
            TryDeleteDirectory(workspace);
        }
        catch (Exception)
        {
            // 丢弃暂存只是清理，失败留给 Recover 处理，不能覆盖原始错误。
        }
    }

    /// <summary>
    /// 提交已校验候选包。existingPackageRoot 非空表示替换：先把旧目录原子改名为根外备份，
    /// 再移入新目录；新目录移入失败会把备份移回原处。整个过程由根外 journal 保护，
    /// 进程在任意一步崩溃都可以由 <see cref="Recover"/> 还原或完成清理。
    /// </summary>
    public PackageInstallReceipt CommitInstall(
        StagedPluginPackage staged,
        string packagesRoot,
        string transactionRoot,
        string? existingPackageRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staged);
        cancellationToken.ThrowIfCancellationRequested();
        var packagesFull = FullDirectory(packagesRoot);
        var transactionFull = FullDirectory(transactionRoot);
        if (IsSameOrInside(transactionFull, packagesFull))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件事务目录不能位于 packages 目录内。");
        if (!string.Equals(Path.GetPathRoot(transactionFull), Path.GetPathRoot(packagesFull), StringComparison.OrdinalIgnoreCase))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件事务目录必须与 packages 目录位于同一磁盘卷。");
        if (!ManifestValidator.IsValidPackageId(staged.Id))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件包 ID 无效，拒绝提交。");
        try
        {
            Directory.CreateDirectory(packagesFull);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw MapIo(exception, "无法创建 packages 目录。");
        }

        var staging = FullDirectory(staged.StagingDirectory);
        var workspace = FullDirectory(staged.WorkspaceDirectory);
        if (!IsSameOrInside(staging, workspace) || !IsInside(staging, transactionFull) || !Directory.Exists(staging))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "候选包暂存目录已失效或不在事务目录内。");

        var destination = Path.Combine(packagesFull, staged.Id);
        EnsureDirectChild(destination, packagesFull, "目标");

        string? existing = null;
        if (!string.IsNullOrWhiteSpace(existingPackageRoot))
        {
            var supplied = FullDirectory(existingPackageRoot);
            if (IsSameOrInside(supplied, packagesFull) && Directory.Exists(supplied))
                existing = supplied;
        }

        if (Directory.Exists(destination) && !string.Equals(destination, existing, StringComparison.OrdinalIgnoreCase))
            throw new PackageTransactionException(PackageTransactionError.AlreadyInstalled, "目标插件目录已存在；替换前必须先确认并停止旧版本。");
        if (existing is null && Directory.Exists(destination))
            throw new PackageTransactionException(PackageTransactionError.AlreadyInstalled, "目标插件目录已存在；替换前必须先确认并停止旧版本。");

        var journalPath = Path.Combine(transactionFull, JournalFileName);
        if (File.Exists(journalPath))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "存在尚未恢复的插件事务，请先完成启动恢复。");

        var backup = Path.Combine(transactionFull, "backup-" + staged.Id + "-" + Guid.NewGuid().ToString("N"));
        var previousVersion = existing is not null ? TryReadManifestField(existing, "version") : null;
        var previousId = existing is not null ? TryReadManifestField(existing, "id") : null;
        var journal = new InstallJournal
        {
            Operation = "install",
            PackageId = staged.Id,
            StagingDirectory = staging,
            WorkspaceDirectory = workspace,
            Destination = destination,
            PreviousRoot = existing,
            BackupDirectory = backup,
            HadExisting = existing is not null,
            Version = staged.Version,
            PreviousVersion = previousVersion,
            PreviousId = previousId,
            PreviousDigest = existing is not null ? ComputeDirectoryDigest(existing) : null,
            CandidateDigest = ComputeDirectoryDigest(staging),
        };

        try
        {
            WriteJournal(journalPath, journal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw MapIo(exception, "无法写入插件事务日志，未修改任何插件目录。");
        }

        var backupCreated = false;
        try
        {
            if (existing is not null)
            {
                try
                {
                    hooks.MoveDirectory(existing, backup);
                    backupCreated = true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    TryDeleteFile(journalPath);
                    throw MapIo(exception, "无法移走旧插件目录，旧版本保持原样。");
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                hooks.MoveDirectory(staging, destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (backupCreated)
                {
                    try
                    {
                        if (existing is not null && !Directory.Exists(existing))
                            hooks.MoveDirectory(backup, existing);
                        backupCreated = false;
                    }
                    catch (Exception rollbackException) when (rollbackException is IOException or UnauthorizedAccessException)
                    {
                        // 回滚也失败：保留 journal 和备份，交给下次启动恢复，绝不能删掉唯一旧副本。
                        throw new PackageTransactionException(
                            PackageTransactionError.InvalidState,
                            "新插件目录切换失败且旧版本回滚失败；旧版本备份保留在 " + backup + "，请重启宿主自动恢复。",
                            rollbackException);
                    }
                }

                TryDeleteFile(journalPath);
                if (exception is OperationCanceledException)
                    throw;
                throw MapIo(exception, backupCreated ? "无法安装插件目录，旧版本未能恢复。" : "无法安装插件目录，旧版本保持原样。");
            }
        }
        finally
        {
            // 走到这里时：要么已成功切换，要么已回滚/未动旧目录。journal 只在仍有备份待清时保留。
        }

        var cleanupPending = false;
        if (backupCreated || existing is null)
        {
            // 成功提交后旧备份不再是唯一副本，可以清理；清理失败保留 journal 供下次启动继续。
            if (backupCreated && !TryDeleteDirectory(backup))
                cleanupPending = true;
            // 新安装没有旧备份时，workspace 仍是唯一待清理暂存；它清理失败也必须保留 journal 供下次恢复，不能报告已完全清理。
            if (!TryDeleteDirectory(workspace))
                cleanupPending = true;
            if (!cleanupPending)
            {
                if (!TryDeleteFile(journalPath))
                    cleanupPending = true;
            }
        }

        return new PackageInstallReceipt(staged.Id, destination, existing is not null, cleanupPending);
    }

    /// <summary>把包目录原子改名为根外回收站条目，再尽力删除回收站；改名失败时原目录完全不动。</summary>
    public PackageUninstallReceipt Uninstall(string packageId, string packageRoot, string packagesRoot, string transactionRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageRoot);
        var packagesFull = FullDirectory(packagesRoot);
        var transactionFull = FullDirectory(transactionRoot);
        if (IsSameOrInside(transactionFull, packagesFull))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件事务目录不能位于 packages 目录内。");
        if (!string.Equals(Path.GetPathRoot(transactionFull), Path.GetPathRoot(packagesFull), StringComparison.OrdinalIgnoreCase))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "插件事务目录必须与 packages 目录位于同一磁盘卷。");
        var source = FullDirectory(packageRoot);
        EnsureDirectChild(source, packagesFull, "待卸载目录");
        if (!Directory.Exists(source))
            throw new PackageTransactionException(PackageTransactionError.NotFound, "插件目录不存在。");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Directory.CreateDirectory(transactionFull);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw MapIo(exception, "无法准备插件回收目录。");
        }

        var journalPath = Path.Combine(transactionFull, JournalFileName);
        if (File.Exists(journalPath))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "存在尚未恢复的插件事务，请先完成启动恢复。");

        var safeId = string.Concat(packageId.Select(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '_'));
        var trash = Path.Combine(transactionFull, "trash-" + safeId + "-" + Guid.NewGuid().ToString("N"));
        var journal = new UninstallJournal { Operation = "uninstall", PackageId = packageId, PackageRoot = source, TrashDirectory = trash };
        try
        {
            WriteJournal(journalPath, journal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw MapIo(exception, "无法写入插件事务日志，未修改任何插件目录。");
        }

        try
        {
            hooks.MoveDirectory(source, trash);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(journalPath);
            throw MapIo(exception, "无法移走插件目录（文件可能仍被占用），原目录保持完整。");
        }

        var cleanupPending = !TryDeleteDirectory(trash);
        if (!cleanupPending && !TryDeleteFile(journalPath))
            cleanupPending = true;
        return new PackageUninstallReceipt(packageId, source, trash, cleanupPending);
    }

    /// <summary>导出到目标同目录的唯一临时 zip，完整重读校验后才原子替换目标；失败不伤已有目标。</summary>
    public PackageExportReceipt Export(string packageRoot, string destinationArchive, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationArchive);
        var source = FullDirectory(packageRoot);
        if (!Directory.Exists(source))
            throw new PackageTransactionException(PackageTransactionError.NotFound, "插件目录不存在。");
        var destination = Path.GetFullPath(destinationArchive);
        if (IsSameOrInside(destination, source))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "不能把插件包导出到插件目录内部。");
        var parent = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(parent))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, "导出目标路径无效。");
        var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(parent);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var file in EnumerateFilesSafely(source))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
                    archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                }
            }

            // 重新打开并完整读取每个条目，确认中央目录、压缩流和 CRC 都可用后，才允许替换已有导出。
            using (var check = ZipFile.OpenRead(temporary))
            {
                if (!check.Entries.Any(entry => string.Equals(entry.FullName.Replace('\\', '/'), "package.json", StringComparison.OrdinalIgnoreCase)))
                    throw new PackageTransactionException(PackageTransactionError.InvalidState, "导出的压缩包缺少 package.json。");
                foreach (var entry in check.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var input = entry.Open();
                    input.CopyTo(Stream.Null);
                }
            }

            hooks.MoveFileOverwrite(temporary, destination);
            return new PackageExportReceipt(source, destination, new FileInfo(destination).Length);
        }
        catch (PackageTransactionException)
        {
            TryDeleteFile(temporary);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(temporary);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            TryDeleteFile(temporary);
            throw MapIo(exception, "导出插件包失败，已有导出文件保持不变。");
        }
    }

    /// <summary>
    /// 启动恢复入口：在包发现/运行时启动之前调用。处理根外 journal 未完成的安装替换/卸载，
    /// 并把旧版本留在 packages 根内的 *.staging-xxxxxx 临时目录提升为正式包或移入隔离区。
    /// 不抛异常；无法安全判断的情况只记录到 Errors 并且绝不删除数据。
    /// </summary>
    public PackageRecoveryReport Recover(string packagesRoot, string transactionRoot, CancellationToken cancellationToken = default)
    {
        var report = new PackageRecoveryReport();
        try
        {
            var packagesFull = FullDirectory(packagesRoot);
            var transactionFull = FullDirectory(transactionRoot);
            if (IsSameOrInside(transactionFull, packagesFull))
            {
                report.Errors.Add("插件事务目录位于 packages 目录内，拒绝恢复。");
                return report;
            }

            if (Directory.Exists(transactionFull))
                RecoverJournal(packagesFull, transactionFull, report, cancellationToken);

            if (Directory.Exists(packagesFull))
                RecoverLegacyStaging(packagesFull, transactionFull, report, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            report.Errors.Add("插件事务恢复中断：" + exception.Message);
        }

        return report;
    }

    private void RecoverJournal(string packagesFull, string transactionFull, PackageRecoveryReport report, CancellationToken cancellationToken)
    {
        var journalPath = Path.Combine(transactionFull, JournalFileName);
        if (!File.Exists(journalPath))
            return;
        string operation;
        string raw;
        try
        {
            raw = File.ReadAllText(journalPath);
            using var document = JsonDocument.Parse(raw);
            operation = document.RootElement.TryGetProperty("Operation", out var op) ? op.GetString() ?? string.Empty : string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            report.Errors.Add("插件事务日志无法读取，未改动任何插件目录：" + exception.Message);
            return;
        }

        if (string.Equals(operation, "install", StringComparison.Ordinal))
            RecoverInstall(raw, packagesFull, transactionFull, report);
        else if (string.Equals(operation, "uninstall", StringComparison.Ordinal))
            RecoverUninstall(raw, packagesFull, transactionFull, report);
        else
            report.Errors.Add("未知的插件事务类型：" + operation + "；未改动任何插件目录。");
    }

    private static void RecoverInstall(string raw, string packagesFull, string transactionFull, PackageRecoveryReport report)
    {
        InstallJournal probe;
        try
        {
            probe = JsonSerializer.Deserialize<InstallJournal>(raw, JournalJson) ?? throw new JsonException("empty install journal");
        }
        catch (JsonException exception)
        {
            report.Errors.Add("安装事务日志损坏，未改动任何插件目录：" + exception.Message);
            return;
        }

        // r10 及更早日志没有记录旧版本/候选摘要，只按它们自己的格式安全清理能确定的部分；新日志必须按阶段与角色摘要核对。
        if (string.IsNullOrWhiteSpace(probe.CandidateDigest))
        {
            RecoverInstallLegacy(raw, packagesFull, transactionFull, report);
            return;
        }

        var journal = probe;
        var journalPath = Path.Combine(transactionFull, JournalFileName);
        var destination = journal.Destination;
        var backup = journal.BackupDirectory;
        var staging = journal.StagingDirectory;
        var workspace = journal.WorkspaceDirectory;
        var previous = journal.PreviousRoot;
        void Fail(string message)
        {
            report.Errors.Add(message);
            report.UnresolvedPackageIds.Add(journal.PackageId);
            foreach (var candidate in new[] { destination, previous })
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(candidate)) report.UnresolvedRoots.Add(FullDirectory(candidate));
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
        }

        if (!ManifestValidator.IsValidPackageId(journal.PackageId)
            || !IsDirectChild(destination, packagesFull)
            || !string.Equals(FullDirectory(destination), Path.Combine(packagesFull, journal.PackageId), StringComparison.OrdinalIgnoreCase)
            || !IsDirectChild(backup, transactionFull)
            || !IsDirectChild(workspace, transactionFull)
            || !IsSameOrInside(staging, workspace)
            || string.Equals(FullDirectory(backup), FullDirectory(workspace), StringComparison.OrdinalIgnoreCase))
        {
            Fail("安装事务日志中的包 ID/路径/事务归属不在预期范围内，拒绝恢复。");
            return;
        }
        if (string.IsNullOrWhiteSpace(journal.Version)
            || (journal.HadExisting && (string.IsNullOrWhiteSpace(previous) || !IsDirectChild(previous, packagesFull)
                || string.IsNullOrWhiteSpace(journal.PreviousDigest) || string.IsNullOrWhiteSpace(journal.PreviousVersion)
                || string.IsNullOrWhiteSpace(journal.PreviousId))))
        {
            Fail("安装事务日志缺少旧包身份/版本/摘要或候选身份信息，证据不足，原样保留并暂停自动加载该插件。");
            return;
        }

        var destinationExists = Directory.Exists(destination);
        var backupExists = Directory.Exists(backup);
        var stagingExists = Directory.Exists(staging);
        bool directoryExists(string? path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

        bool Verify(string directory, bool isNew, string label, bool reportFailure = true)
        {
            void Reject(string message)
            {
                if (reportFailure) Fail(message);
            }
            try
            {
                var manifestPath = Path.Combine(directory, "package.json");
                if (!File.Exists(manifestPath))
                {
                    Reject(label + "缺少 package.json，拒绝自动恢复（全部目录原样保留）。");
                    return false;
                }
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = document.RootElement;
                var id = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
                var version = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var versionProperty) ? versionProperty.GetString() : null;
                var expectedId = isNew ? journal.PackageId : journal.PreviousId;
                var expectedVersion = isNew ? journal.Version : journal.PreviousVersion;
                var expectedDigest = isNew ? journal.CandidateDigest : journal.PreviousDigest;
                if (!string.Equals(id, expectedId, StringComparison.OrdinalIgnoreCase))
                {
                    Reject(label + "清单的包身份与事务记录不一致，拒绝自动恢复。");
                    return false;
                }
                if (!string.Equals(version, expectedVersion, StringComparison.Ordinal))
                {
                    Reject(label + "清单的安装版本与事务记录不一致，拒绝自动恢复。");
                    return false;
                }
                var actualDigest = ComputeDirectoryDigest(directory);
                if (!string.Equals(actualDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
                {
                    // 第34轮之前已持久化的严格日志可能存的是旧v1目录摘要。仅对既有日志做只读兼容核验；
                    // 新提交/新日志只写v2。含任何重解析点的树不降级到会漏目录项且可能跟随链接的v1。
                    string? legacyDigest = null;
                    if (expectedDigest is { Length: 64 } && expectedDigest.All(Uri.IsHexDigit))
                        legacyDigest = TryComputeLegacyDirectoryDigestV1(directory);
                    if (legacyDigest is null || !string.Equals(legacyDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
                    {
                        Reject(label + "的内容摘要与事务记录不一致，拒绝自动恢复。");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
            {
                Reject(label + "清单/内容不可读，拒绝自动恢复：" + exception.Message);
                return false;
            }
        }

        bool FinishPending(string what)
        {
            if (!TryDeleteDirectory(workspace))
            {
                Fail("无法清理未提交/已回滚事务的暂存目录，原包保持原样：" + workspace);
                return false;
            }
            if (!TryDeleteFile(journalPath))
            {
                Fail("事务内容已处理，但 journal 无法删除，将在下次启动重试：" + journalPath);
                return false;
            }
            report.Cleaned.Add(journal.PackageId + "：" + what);
            return true;
        }

        bool FinishCommitted()
        {
            if (backupExists && !TryDeleteDirectory(backup))
            {
                Fail("新版本已就位，但旧备份未能删除，将在下次启动重试：" + backup);
                return false;
            }
            if (!TryDeleteDirectory(workspace))
            {
                Fail("新版本已就位，但暂存工作区未能清理，将在下次启动重试：" + workspace);
                return false;
            }
            if (!TryDeleteFile(journalPath))
            {
                Fail("事务内容已处理，但 journal 无法删除，将在下次启动重试：" + journalPath);
                return false;
            }
            report.Recovered.Add(journal.PackageId + "：替换事务已完成，新版本位于 " + destination);
            return true;
        }

        bool RestoreOld()
        {
            if (Directory.Exists(previous))
            {
                Fail("旧包目标路径已存在但备份尚未恢复，状态不明确，原样保留全部目录。");
                return false;
            }
            try
            {
                Directory.Move(backup, previous!);
                backupExists = false;
                report.RolledBack.Add(journal.PackageId + "：已从备份恢复旧版本 " + previous);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Fail("恢复旧插件目录失败（备份仍保留）：" + exception.Message);
                return false;
            }
        }

        var samePathUpgrade = journal.HadExisting && string.Equals(FullDirectory(previous!), FullDirectory(destination), StringComparison.OrdinalIgnoreCase);
        if (destinationExists && backupExists && stagingExists)
        {
            Fail("安装事务状态不明确（目标与旧备份、暂存目录同时存在），已原样保留全部目录并暂停加载该插件。");
            report.Quarantined.Add(journal.PackageId + "：目标、旧备份、暂存候选三份目录同时存在，已原样隔离（不移动、不删除任何一份）并暂停自动加载：" + destination);
            return;
        }
        if (backupExists && directoryExists(previous)
            && !string.Equals(FullDirectory(previous!), FullDirectory(destination), StringComparison.OrdinalIgnoreCase))
        {
            // 异路径升级的旧目录已移入备份后，previous 原路径理应为空；同路径时 destination 就是新目标，另行核验角色。
            Fail("旧备份与旧路径同时存在，状态不明确，原样保留全部目录。");
            return;
        }

        if (backupExists)
        {
            if (destinationExists)
            {
                if (!stagingExists && Verify(destination, true, "目标包") && FinishCommitted()) return;
                Fail("目标与旧备份同时存在但目标不是已核验的新版本，拒绝删除备份或覆盖目标。");
                return;
            }
            if (!Verify(backup, false, "旧版本备份")) return;
            // 旧目录已改名备份、新目录尚未就位：备份严格匹配旧身份/版本/摘要即为可恢复的权威副本。
            // 尚未提交的候选即使损坏或只剩下空壳也从未发布，不应用它阻断旧版本回滚；与已核验旧目标清理残留同一边界。
            if (RestoreOld()) FinishPending("旧版本已原路恢复，未提交的新候选已清理。");
            return;
        }

        if (destinationExists && stagingExists)
        {
            if (!samePathUpgrade)
            {
                Fail("安装事务在目标已存在时仍保留暂存候选，状态不明确，原样保留全部目录。");
                return;
            }
            // 旧目录尚未改名为备份：同路径升级的 destination 是可证明旧包，不能拿新版本号去误判它。
            // 候选目录可能是上次清理被文件系统对象阻断后留下的空壳/半成品，不再要求它仍完整；
            // 只要正式目标通过摘要核验确为旧版本，未提交候选和清理残留就都不会是唯一可安装版本。
            if (Verify(destination, false, "目标处的旧版本"))
                FinishPending("升级切换前中断，已核验旧版本原样，未提交的候选及清理残留已清除。");
            return;
        }

        if (destinationExists)
        {
            if (!stagingExists)
            {
                // 同路径升级的候选可能连同空目录壳在清理中被删除；正式目录完整匹配旧摘要时，事务仍是未切换的清理残留。
                // 这是无报告的身份探测：新版本已提交且仅余清理时，不能把探测旧版本的预期不匹配写成错误或未决。
                if (samePathUpgrade && Verify(destination, false, "目标处的旧版本", reportFailure: false))
                {
                    FinishPending("升级切换前清理中断，已核验旧版本原样，清理残留后继续使用旧版本。");
                    return;
                }

                // 新日志在切换前已有摘要：没有备份、没有暂存时，只接受确实已就位的新包或仍原样的旧包。
                try
                {
                    if (Verify(destination, true, "目标包") && FinishCommitted()) return;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
                {
                    Fail("目标包验证异常，原样保留：" + exception.Message);
                }
                return;
            }
            Fail("安装事务的目标布局无法按已知阶段解释，原样保留全部目录。");
            return;
        }

        if (!journal.HadExisting)
        {
            // 全新安装没有旧版本可分回滚；写日志后首次Move尚未发生（或已中断且新目标仍不存在）时，
            // workspace只是从未发布的候选。清理它和journal，不能错误套用升级的“旧路径必须存在”检查。
            FinishPending("未提交的新安装候选已清理，未发布任何版本。");
            return;
        }

        if (stagingExists || directoryExists(previous))
        {
            if (!directoryExists(previous))
            {
                Fail("旧版本原路径不存在且无备份，无法确认旧包完整，原样保留。");
                return;
            }
            if (!samePathUpgrade)
            {
                // 异路径升级尚未切换到新位置时，旧版本仍在原路径。严格核验其身份/版本/摘要成功后即可清理
                // 从未提交的候选；候选完整或损坏都不影响已核验旧版本继续使用，不以暂存内容阻断恢复。
                if (Verify(previous!, false, "旧版本原路径"))
                    FinishPending("升级切换前中断，旧版本仍在原路径，未提交的候选已清理。");
                return;
            }
            // 同路径旧包在 destination 却不存在，无法证明旧包仍完整。
            Fail("同路径升级的旧版本目标不存在且无备份，原样保留事务。");
            return;
        }

        Fail("旧插件目录与其备份均不存在，无法自动恢复：" + previous);
    }

    private static void RecoverInstallLegacy(string raw, string packagesFull, string transactionFull, PackageRecoveryReport report)
    {
        InstallJournal journal;
        try
        {
            journal = JsonSerializer.Deserialize<InstallJournal>(raw, JournalJson) ?? throw new JsonException("empty install journal");
        }
        catch (JsonException exception)
        {
            report.Errors.Add("安装事务日志损坏，未改动任何插件目录：" + exception.Message);
            return;
        }

        var journalPath = Path.Combine(transactionFull, JournalFileName);
        var destination = journal.Destination;
        var backup = journal.BackupDirectory;
        var staging = journal.StagingDirectory;
        var workspace = journal.WorkspaceDirectory;
        var previous = journal.PreviousRoot;
        void Fail(string message)
        {
            report.Errors.Add(message);
            if (!string.IsNullOrWhiteSpace(journal.PackageId)) report.UnresolvedPackageIds.Add(journal.PackageId);
            try
            {
                if (!string.IsNullOrWhiteSpace(destination)) report.UnresolvedRoots.Add(FullDirectory(destination));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        // 只读校验事务归属：日志必须指向 packages 根下的 <PackageId>，备份与工作区必须是事务根的直接子目录，
        // staging 属于本事务工作区；不会因为日志字段被替换而移动/删除其他目录。
        if (!ManifestValidator.IsValidPackageId(journal.PackageId)
            || !IsDirectChild(destination, packagesFull)
            || !string.Equals(FullDirectory(destination), Path.Combine(packagesFull, journal.PackageId), StringComparison.OrdinalIgnoreCase)
            || !IsDirectChild(backup, transactionFull)
            || !IsDirectChild(workspace, transactionFull)
            || !IsSameOrInside(staging, workspace)
            || string.Equals(FullDirectory(backup), FullDirectory(workspace), StringComparison.OrdinalIgnoreCase))
        {
            Fail("安装事务日志中的包 ID/路径/事务归属不在预期范围内，拒绝恢复。");
            return;
        }

        if (journal.HadExisting && (string.IsNullOrWhiteSpace(previous) || !IsDirectChild(previous, packagesFull)))
        {
            Fail("安装事务日志缺少合法的旧版本目录，拒绝恢复。");
            return;
        }

        var destinationExists = Directory.Exists(destination);
        var backupExists = Directory.Exists(backup);
        var stagingExists = Directory.Exists(staging);

        // 在任何修改之前完成全部只读判定：三份目录同时存在时不清理、不移动、不覆盖任何一份，原样保留现场。
        if (destinationExists && backupExists && stagingExists)
        {
            Fail("安装事务状态不明确（目标与旧备份、暂存目录同时存在），已原样保留全部目录并暂停加载该插件。");
            report.Quarantined.Add(journal.PackageId + "：目标、旧备份、暂存候选三份目录同时存在，已原样隔离（不移动、不删除任何一份）并暂停自动加载：" + destination);
            return;
        }
        if (backupExists && !journal.HadExisting)
        {
            Fail("安装事务日志声称没有旧版本，但备份目录存在；原样保留全部目录并暂停加载该插件。");
            return;
        }

        var strictManifest = !string.IsNullOrWhiteSpace(journal.Version);
        bool VerifyCandidate(string directory, bool exactVersion, string label)
        {
            var manifestPath = Path.Combine(directory, "package.json");
            if (!File.Exists(manifestPath))
            {
                if (strictManifest)
                {
                    Fail(label + "缺少 package.json，拒绝自动恢复（全部目录原样保留）。");
                    return false;
                }
                return true; // 旧版日志没有版本字段：兼容只有标记文件的旧测试/旧事务，仅做最小核对。
            }

            string? id;
            string? version;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                id = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("id", out var idProperty)
                    ? idProperty.GetString() : null;
                version = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("version", out var versionProperty)
                    ? versionProperty.GetString() : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                Fail(label + "的清单不可读，拒绝自动恢复：" + exception.Message);
                return false;
            }

            if (!string.Equals(id, journal.PackageId, StringComparison.OrdinalIgnoreCase))
            {
                Fail(label + "清单的包 ID 与事务不一致，拒绝自动恢复。");
                return false;
            }
            if (exactVersion && !string.Equals(version, journal.Version, StringComparison.Ordinal))
            {
                Fail(label + "清单的安装版本与事务不一致，拒绝自动恢复。");
                return false;
            }
            return true;
        }

        if (destinationExists && !VerifyCandidate(destination, strictManifest, "目标包")) return;
        if (backupExists && !VerifyCandidate(backup, false, "旧版本备份")) return;
        // 无版本旧日志的恢复分支从不把暂存提升为权威版本，只会在已核验旧版本后清理工作区。
        // 暂存是从未提交的候选，损坏、清单不可读或内容不符都不应阻断健康旧版本继续使用。
        // 有版本过渡日志仍先核验候选身份，随后按缺摘要证据不足保留现场。
        if (strictManifest && stagingExists && !VerifyCandidate(staging, strictManifest, "暂存候选包")) return;

        // 带版本但无摘要的过渡格式：清单版本/ID 不能证明整目录内容完整。没有两份摘要就不能证明删除旧备份安全，
        // 也不能把候选误提交。与新版日志的保守边界对齐，只报告未决并保留全部目录；仅无版本的更早标记日志仍走兼容清理。
        if (!string.IsNullOrWhiteSpace(journal.Version))
        {
            Fail("旧版安装事务日志缺少候选/旧版本内容摘要，证据不足，拒绝自动移动或删除任何目录；原样保留并暂停加载该插件。");
            return;
        }

        // 无版本标记格式允许双方都只有标记文件，但绝不能把“目标目录存在”当作完整替换证据：
        // 备份具有真实包清单而目标缺清单时，清理旧备份会直接丢掉唯一可安装版本。停止在只读检查阶段，保留全部现场。
        if (!strictManifest && backupExists && destinationExists
            && !File.Exists(Path.Combine(destination, "package.json"))
            && File.Exists(Path.Combine(backup, "package.json")))
        {
            Fail("旧版安装事务的备份含有包清单，但目标缺少 package.json；无版本日志无法证明替换已提交，拒绝删除旧备份。");
            return;
        }

        // 旧版无版本日志也记录了PreviousRoot：异路径升级尚未切换时旧版本仍留在该原路径，而不是destination。
        // 只读核验旧目录的清单身份，通过后保留它并清候选；不能让下面的“旧版应位于destination/备份”假设把它误报为不存在。
        var samePathLegacyUpgrade = journal.HadExisting
            && string.Equals(FullDirectory(previous!), FullDirectory(destination), StringComparison.OrdinalIgnoreCase);
        var oldStillAtPrevious = journal.HadExisting && !samePathLegacyUpgrade && Directory.Exists(previous!);
        if (oldStillAtPrevious && !VerifyCandidate(previous!, false, "旧版本原路径")) return;

        // 以上全部为只读检查；从此处起才允许修改目录。
        var interruptedBeforeCutover = stagingExists && !backupExists;
        if (backupExists)
        {
            if (!destinationExists)
            {
                // 旧目录已改名备份、新目录尚未就位：只撤销改名，恢复旧版本原路径。
                try
                {
                    Directory.Move(backup, previous!);
                    report.RolledBack.Add(journal.PackageId + "：已从备份恢复旧版本 " + previous);
                    backupExists = false;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Fail("恢复旧插件目录失败（备份仍保留）：" + exception.Message);
                    return;
                }
            }
            else if (!string.Equals(backup, previous, StringComparison.OrdinalIgnoreCase))
            {
                // 新目录已就位且身份核对通过：事务已经提交，旧备份只用于兜底，清理它。
                if (TryDeleteDirectory(backup))
                    report.Cleaned.Add(journal.PackageId + "：已清理旧版本备份 " + backup);
                else
                {
                    Fail("新版本已就位，但旧备份未能删除，将在下次启动重试：" + backup);
                    return;
                }
            }
        }
        else if (!destinationExists && journal.HadExisting && !oldStillAtPrevious)
        {
            Fail("旧插件目录与其备份均不存在，无法自动恢复：" + (previous ?? journal.PackageId));
            return;
        }

        // 到这里：要么新版本在 destination（提交完成），要么旧版本仍在 destination 且事务未切换。
        var stagingStillExists = Directory.Exists(staging);
        if (stagingStillExists && backupExists)
        {
            Fail("安装事务状态不明确（目标与旧备份、暂存目录同时存在），已原样保留全部目录并暂停加载该插件。");
            return;
        }

        if (!TryDeleteDirectory(workspace))
        {
            Fail("无法清理事务暂存目录：" + workspace);
            return;
        }

        if (TryDeleteFile(journalPath))
        {
            if (interruptedBeforeCutover)
                report.Cleaned.Add(journal.PackageId + "：未提交的安装事务已清理，未改动的旧版本保持原样。");
            else if (Directory.Exists(destination) && journal.HadExisting && report.RolledBack.Count == 0)
                report.Recovered.Add(journal.PackageId + "：替换事务已完成，新版本位于 " + destination);
            else if (!journal.HadExisting && Directory.Exists(destination))
                report.Recovered.Add(journal.PackageId + "：安装事务已完成，新版本位于 " + destination);
            else
                report.Cleaned.Add(journal.PackageId + "：安装事务已清理。");
        }
        else
        {
            Fail("事务内容已处理，但 journal 无法删除，将在下次启动重试：" + journalPath);
        }
    }

    private static void RecoverUninstall(string raw, string packagesFull, string transactionFull, PackageRecoveryReport report)
    {
        UninstallJournal journal;
        try
        {
            journal = JsonSerializer.Deserialize<UninstallJournal>(raw, JournalJson) ?? throw new JsonException("empty uninstall journal");
        }
        catch (JsonException exception)
        {
            report.Errors.Add("卸载事务日志损坏，未改动任何插件目录：" + exception.Message);
            return;
        }

        var source = journal.PackageRoot;
        var trash = journal.TrashDirectory;
        void FailUninstall(string message)
        {
            report.Errors.Add(message);
            if (!string.IsNullOrWhiteSpace(journal.PackageId)) report.UnresolvedPackageIds.Add(journal.PackageId);
            try
            {
                if (!string.IsNullOrWhiteSpace(source)) report.UnresolvedRoots.Add(FullDirectory(source));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (!ManifestValidator.IsValidPackageId(journal.PackageId)
            || !IsDirectChild(source, packagesFull)
            || !string.Equals(FullDirectory(source), Path.Combine(packagesFull, journal.PackageId), StringComparison.OrdinalIgnoreCase)
            || !IsDirectChild(trash, transactionFull) || !IsInside(trash, transactionFull))
        {
            FailUninstall("卸载事务日志中的包 ID/路径/事务归属不在预期范围内，拒绝恢复。");
            return;
        }

        var sourceExists = Directory.Exists(source);
        var trashExists = Directory.Exists(trash);
        if (sourceExists && trashExists)
        {
            FailUninstall("卸载事务状态不明确（原目录与回收站同时存在），保留全部目录等待人工处理。");
            return;
        }
        // Uninstall先删回收站再删journal；后一步失败会返回CleanupPending=true并保留日志。
        // 下次恢复时原目录与回收站都已不存在正是该提交后清理阶段，日志删除应可幂等重试，不能误报未确认并永久阻断。

        if (sourceExists)
        {
            // 改名尚未发生：卸载从未生效，保留原目录并清理日志。
            if (TryDeleteFile(Path.Combine(transactionFull, JournalFileName)))
                report.Cleaned.Add(journal.PackageId + "：卸载事务未提交，原目录保持原样。");
            else
                FailUninstall("无法删除未提交的卸载日志：" + journal.PackageId);
            return;
        }

        if (trashExists && !TryDeleteDirectory(trash))
        {
            FailUninstall("插件已移入回收站，但回收站清理失败（已不在 packages 根内）：" + trash);
            return;
        }

        if (TryDeleteFile(Path.Combine(transactionFull, JournalFileName)))
        {
            if (trashExists)
                report.Recovered.Add(journal.PackageId + "：卸载事务已完成并清理回收站。");
            else
                report.Cleaned.Add(journal.PackageId + "：卸载事务已完成。");
        }
        else
        {
            FailUninstall("卸载内容已处理，但 journal 无法删除，将在下次启动重试：" + journal.PackageId);
        }
    }

    private void RecoverLegacyStaging(string packagesFull, string transactionFull, PackageRecoveryReport report, CancellationToken cancellationToken)
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(packagesFull);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add("无法枚举 packages 目录以检查遗留暂存：" + exception.Message);
            return;
        }

        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            var marker = name.IndexOf(".staging-", StringComparison.OrdinalIgnoreCase);
            if (marker <= 0 || name.Length - marker - ".staging-".Length != 6)
                continue;
            var suffix = name[(marker + ".staging-".Length)..];
            if (!suffix.All(Uri.IsHexDigit))
                continue;
            var targetId = name[..marker];
            if (!ManifestValidator.IsValidPackageId(targetId))
                continue;
            var targetPath = Path.Combine(packagesFull, targetId);
            try
            {
                // 包ID允许点、连字符和小写十六进制段，所以已发布插件自身也可能合法地命名为
                // "<id>.staging-xxxxxx"。若清单解析成功且自身ID等于完整目录名，它就是已安装身份的候选，
                // 不得仅因当前宿主不兼容或内容未完整校验而移走；是否可加载/完整仍由发现与验证流程判断。
                // 真正旧暂存的清单ID是去掉后缀的目标ID，不通过自身份校验，继续按下面的候选流程处理。
                if (IsSelfIdentifiedInstalledPackage(directory, name)) continue;
                Directory.CreateDirectory(transactionFull);
                var validStaging = TryValidateLegacyStaging(directory, targetId);
                if (!validStaging)
                {
                    // 能走到这里说明当前宿主不能提升它，但完整候选可能由更新（或更旧）宿主写入。兼容性是宿主相对条件，
                    // 不是“损坏暂存”的证据；原位保留，待兼容宿主恢复，既不跨过现有校验强行发布，也不把它移出发现根。
                    if (TryValidateLegacyStaging(directory, targetId, requireCurrentHostCompatibility: false))
                    {
                        report.DeferredForOtherHost.Add("结构完整的遗留暂存与当前宿主版本不兼容，已原位保留待兼容宿主恢复：" + name);
                        continue;
                    }
                    var quarantine = Path.Combine(transactionFull, "quarantine-legacy-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.Move(directory, quarantine);
                    report.Quarantined.Add("不完整的遗留暂存目录已移出 packages 根：" + name + " -> " + quarantine);
                    continue;
                }

                if (!Directory.Exists(targetPath))
                {
                    Directory.Move(directory, targetPath);
                    report.Recovered.Add("遗留暂存目录 " + name + " 已恢复为正式插件 " + targetId + "（旧版可能在删旧目录时中断）。");
                    continue;
                }

                // 正式目标可能由更新（或限制更高宿主的）版本安装。当前宿主不兼容只说明本进程不能加载它，
                // 不说明正式目录不完整；用保留全部结构约束的校验判断，不能用当前兼容性把正式目标降格成可替换候选。
                var targetValid = TryValidateLegacyStaging(targetPath, targetId, requireCurrentHostCompatibility: false);
                if (!targetValid || IsFileSubset(targetPath, directory))
                {
                    var quarantineOld = Path.Combine(transactionFull, "quarantine-old-" + targetId + "-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.Move(targetPath, quarantineOld);
                    try
                    {
                        Directory.Move(directory, targetPath);
                        report.Quarantined.Add("旧目标可能不完整，已移到隔离区保留：" + quarantineOld);
                        report.Recovered.Add("遗留暂存目录 " + name + " 已提升为正式插件 " + targetId);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        TryMoveBack(quarantineOld, targetPath);
                        report.Errors.Add("遗留暂存提升失败，旧目标已尽量还原：" + exception.Message);
                        // 提升失败时暂存仍在发现根内：登记其ID与真实目录，避免其他已登记未决项导致全量兜底不触发时被自动加载。
                        report.UnresolvedPackageIds.Add(targetId);
                        report.UnresolvedRoots.Add(FullDirectory(directory));
                        if (Directory.Exists(targetPath)) report.UnresolvedRoots.Add(FullDirectory(targetPath));
                    }
                    continue;
                }

                // 目标本身完整且含有与暂存不同的文件（完整的旧版本）：不覆盖，暂存移出发现根保留。
                var quarantineNew = Path.Combine(transactionFull, "quarantine-legacy-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.Move(directory, quarantineNew);
                report.Quarantined.Add("遗留暂存目录已移出 packages 根（目标版本完整，未覆盖）：" + name + " -> " + quarantineNew);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                report.Errors.Add("处理遗留暂存目录失败 " + name + "：" + exception.Message);
                // 仅追加Errors不够：宿主只在完全没有分类时全量停用；有多个问题时必须用ID/根精确隔离这个仍在发现根内的源。
                report.UnresolvedPackageIds.Add(targetId);
                report.UnresolvedRoots.Add(FullDirectory(directory));
                if (Directory.Exists(targetPath)) report.UnresolvedRoots.Add(FullDirectory(targetPath));
            }
        }
    }

    private bool IsSelfIdentifiedInstalledPackage(string directory, string directoryName)
    {
        try
        {
            var manifestPath = Path.Combine(directory, "package.json");
            if (!File.Exists(manifestPath)) return false;
            var manifest = parser.Parse(manifestPath);
            // 只确认稳定身份，不把当前宿主兼容性、入口存在性或依赖是否齐全当成“这是旧暂存”的证据。
            // 已安装但需更新宿主、或文件已部分损坏的自身ID目录，也应留给包发现/修复流程，不据此移动。
            return ManifestValidator.IsValidPackageId(manifest.Id)
                && string.Equals(manifest.Id, directoryName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private bool TryValidateLegacyStaging(string directory, string expectedId, bool requireCurrentHostCompatibility = true)
    {
        try
        {
            var manifestPath = Path.Combine(directory, "package.json");
            if (!File.Exists(manifestPath))
                return false;
            var manifest = parser.Parse(manifestPath);
            if (!string.Equals(manifest.Id, expectedId, StringComparison.OrdinalIgnoreCase))
                return false;
            if (requireCurrentHostCompatibility)
            {
                if (!validator.Validate(manifest, directory).IsValid) return false;
            }
            else if (!validator.ValidateIgnoringCurrentHostCompatibility(manifest, directory).IsValid)
            {
                return false;
            }
            if (manifest.Type == PackageType.Plugin)
            {
                var entry = manifest.EntryPoint;
                if (entry is null || !PackagePathResolver.TryResolve(directory, entry.Assembly, out var assembly) || !File.Exists(assembly))
                    return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsFileSubset(string candidateSubset, string superset)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(candidateSubset, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(candidateSubset, file);
                var other = Path.Combine(superset, relative);
                var info = new FileInfo(file);
                var otherInfo = new FileInfo(other);
                if (!otherInfo.Exists || otherInfo.Length != info.Length)
                    return false;
                // 长度相同不代表是同一文件。旧目标与未提交暂存的同名文件可能只是恰好等长而内容不同
                // （尤其已发布插件与另一个版本）。只有逐字节同一的文件才构成可证明的旧目标子集；
                // 内容不同或不可读时返回false，保留完整正式目录并把暂存移入隔离区。
                using var candidateStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var supersetStream = new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!SHA256.HashData(candidateStream).SequenceEqual(SHA256.HashData(supersetStream)))
                    return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryMoveBack(string source, string destination)
    {
        try
        {
            if (Directory.Exists(source) && !Directory.Exists(destination))
                Directory.Move(source, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ExtractArchive(string archivePath, string workspace, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaximumEntries)
            throw new PackageTransactionException(PackageTransactionError.InvalidArchive, "插件压缩包为空或文件数量超过安全限制。");
        long expandedBytes = 0;
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            expandedBytes += entry.Length;
            if (expandedBytes > MaximumExpandedBytes)
                throw new PackageTransactionException(PackageTransactionError.InvalidArchive, "插件解压后超过 512 MB 安全限制。");
            var normalized = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith('/') || normalized.Contains(':'))
                throw new PackageTransactionException(PackageTransactionError.InvalidArchive, "插件压缩包包含不安全路径：" + entry.FullName);
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
                throw new PackageTransactionException(PackageTransactionError.InvalidArchive, "插件压缩包包含不安全路径：" + entry.FullName);
            var target = Path.GetFullPath(Path.Combine(workspace, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsInside(target, workspace))
                throw new PackageTransactionException(PackageTransactionError.InvalidArchive, "插件压缩包试图写入目标目录之外：" + entry.FullName);
            if (normalized.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            if (!targets.Add(target))
                throw new PackageTransactionException(PackageTransactionError.InvalidArchive, "插件压缩包包含重复条目：" + entry.FullName);
            var parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }

    private static string LocateManifest(string workspace)
    {
        var manifests = new List<string>();
        foreach (var file in Directory.EnumerateFiles(workspace, "package.json", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(workspace, file);
            var depth = relative.Split(RelativeSeparators, StringSplitOptions.RemoveEmptyEntries).Length;
            // 只认根级或单层包装目录中的清单；更深层的示例/node_modules 清单不参与判定。
            if (depth <= 2)
                manifests.Add(file);
        }

        if (manifests.Count == 0)
            throw new PackageTransactionException(PackageTransactionError.MissingManifest, "压缩包里没有可识别的根级 package.json。");
        if (manifests.Count > 1)
            throw new PackageTransactionException(PackageTransactionError.AmbiguousManifest, "压缩包在根目录或一级子目录包含多个 package.json，无法确定唯一插件包。");
        return manifests[0];
    }

    private static IEnumerable<string> EnumerateFilesSafely(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                yield return file;
            }

            foreach (var child in Directory.EnumerateDirectories(directory).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                pending.Push(child);
            }
        }
    }

    private static void WriteJournal<T>(string journalPath, T journal)
    {
        var temporary = journalPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(journal, JournalJson));
            File.Move(temporary, journalPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    /// <summary>
    /// 事务记录身份用的稳定目录摘要 v2：按相对路径排序，覆盖每个目录项（含空目录）、文件长度与全部字节。
    /// 链接/重解析点只记录项类型和目标，不跟随其读取目录内容，避免漏项、循环或把根外文件算入包身份。
    /// </summary>
    private static string ComputeDirectoryDigest(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("exusi-directory-digest-v2\n"));
        var entries = new List<(string Relative, FileSystemInfo Item, bool IsDirectory)>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var child in current.EnumerateFileSystemInfos())
            {
                var attributes = child.Attributes;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var relative = Path.GetRelativePath(directory, child.FullName).Replace('\\', '/');
                entries.Add((relative, child, isDirectory));
                if (isDirectory && (attributes & FileAttributes.ReparsePoint) == 0)
                    pending.Push((DirectoryInfo)child);
            }
        }

        foreach (var entry in entries.OrderBy(item => item.Relative, StringComparer.Ordinal))
        {
            var attributes = entry.Item.Attributes;
            var isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
            var relative = Encoding.UTF8.GetBytes(entry.Relative);
            hash.AppendData([isReparsePoint ? (byte)'R' : entry.IsDirectory ? (byte)'D' : (byte)'F']);
            hash.AppendData(BitConverter.GetBytes(relative.Length));
            hash.AppendData(relative);
            if (isReparsePoint)
            {
                var target = Encoding.UTF8.GetBytes(entry.Item.LinkTarget ?? string.Empty);
                hash.AppendData(BitConverter.GetBytes(target.Length));
                hash.AppendData(target);
                continue;
            }
            if (entry.IsDirectory) continue;

            var info = (FileInfo)entry.Item;
            hash.AppendData(BitConverter.GetBytes(info.Length));
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[81920];
            int read;
            long total = 0;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }
            if (total != info.Length) throw new IOException("插件目录摘要在读取期间发生变化：" + info.FullName);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// 仅用于只读核验旧版本运行时写入严格journal的v1目录摘要，算法忠于第33轮及之前版本：相对路径、文件长度、全部文件字节排序。
    /// v1不记录空目录/链接等目录项，且原实现可能枚举重解析点；所以本兼容路径遇到任何重解析点直接不尝试，绝不用于新事务写入。
    /// </summary>
    private static string? TryComputeLegacyDirectoryDigestV1(string directory)
    {
        var files = new List<FileInfo>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var child in current.EnumerateFileSystemInfos())
            {
                var attributes = child.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push((DirectoryInfo)child);
                else files.Add((FileInfo)child);
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var info in files.OrderBy(file => Path.GetRelativePath(directory, file.FullName), StringComparer.Ordinal))
        {
            var relative = Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, info.FullName).Replace('\\', '/'));
            hash.AppendData(BitConverter.GetBytes(relative.Length));
            hash.AppendData(relative);
            hash.AppendData(BitConverter.GetBytes(info.Length));
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[81920];
            int read;
            long total = 0;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }
            if (total != info.Length) throw new IOException("插件目录摘要在读取期间发生变化：" + info.FullName);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string? TryReadManifestField(string directory, string field)
    {
        try
        {
            var manifest = Path.Combine(directory, "package.json");
            if (!File.Exists(manifest)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static PackageTransactionException MapIo(Exception exception, string message)
    {
        var code = exception switch
        {
            UnauthorizedAccessException => PackageTransactionError.AccessDenied,
            InvalidDataException => PackageTransactionError.InvalidArchive,
            IOException io => ClassifyIo(io),
            _ => PackageTransactionError.IoFailure,
        };
        return new PackageTransactionException(code, message + " " + exception.Message, exception);
    }

    private static PackageTransactionError ClassifyIo(IOException exception)
    {
        var low = exception.HResult & 0xFFFF;
        return low switch
        {
            0x20 or 0x21 => PackageTransactionError.Locked,
            0x70 or 0x27 or 0x6F => PackageTransactionError.InsufficientSpace,
            _ => PackageTransactionError.IoFailure,
        };
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return !Directory.Exists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FullDirectory(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsInside(string candidate, string root)
    {
        var fullCandidate = Path.GetFullPath(candidate);
        var fullRoot = FullDirectory(root) + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrInside(string candidate, string root)
    {
        var fullCandidate = FullDirectory(candidate);
        var fullRoot = FullDirectory(root);
        return string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase) || IsInside(fullCandidate, fullRoot);
    }

    private static bool IsDirectChild(string candidate, string root)
    {
        var fullCandidate = FullDirectory(candidate);
        var parent = Path.GetDirectoryName(fullCandidate);
        return parent is not null && string.Equals(FullDirectory(parent), FullDirectory(root), StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureDirectChild(string candidate, string root, string label)
    {
        if (!IsDirectChild(candidate, root))
            throw new PackageTransactionException(PackageTransactionError.InvalidState, label + "不在 packages 根目录的直接子目录内，拒绝操作。");
    }

    private sealed class InstallJournal
    {
        public string Operation { get; set; } = "install";
        public string PackageId { get; set; } = string.Empty;
        public string StagingDirectory { get; set; } = string.Empty;
        public string WorkspaceDirectory { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string? PreviousRoot { get; set; }
        public string BackupDirectory { get; set; } = string.Empty;
        public bool HadExisting { get; set; }
        /// <summary>新版本号；恢复时据此核对候选/目标清单。旧日志没有该字段时只做向后兼容的最小核对。</summary>
        public string? Version { get; set; }
        /// <summary>r11 起的旧包身份、版本与完整目录摘要；用于在切换前证明 destination 仍是旧包。</summary>
        public string? PreviousId { get; set; }
        public string? PreviousVersion { get; set; }
        public string? PreviousDigest { get; set; }
        /// <summary>r11 起的候选完整目录摘要；旧日志没有该值时走兼容恢复。</summary>
        public string? CandidateDigest { get; set; }
    }

    private sealed class UninstallJournal
    {
        public string Operation { get; set; } = "uninstall";
        public string PackageId { get; set; } = string.Empty;
        public string PackageRoot { get; set; } = string.Empty;
        public string TrashDirectory { get; set; } = string.Empty;
    }
}
