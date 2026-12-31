using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClassIsland.Shared.Helpers;

internal sealed class ConfigGenerationFile
{
    internal ConfigGenerationFile(string targetPath, byte[] content)
    {
        TargetPath = targetPath;
        Content = content;
    }

    internal string TargetPath { get; }
    internal byte[] Content { get; }
}

internal sealed class ConfigGenerationCommitException : Exception
{
    internal ConfigGenerationCommitException(string message, Exception innerException, bool rollbackCompleted,
        IReadOnlyList<Exception> rollbackErrors)
        : base(message, innerException)
    {
        RollbackCompleted = rollbackCompleted;
        RollbackErrors = rollbackErrors;
    }

    internal bool RollbackCompleted { get; }
    internal IReadOnlyList<Exception> RollbackErrors { get; }
}

/// <summary>一次已越过提交点的整代写入结果。清理失败不代表回滚：新代已经持久提交，只是日志/目录尚待重试清理。</summary>
internal sealed class ConfigGenerationCommitResult
{
    internal ConfigGenerationCommitResult(bool committed, bool cleanupPending, bool journalActive, string? message = null)
    {
        Committed = committed;
        CleanupPending = cleanupPending;
        JournalActive = journalActive;
        Message = message;
    }

    internal bool Committed { get; }
    internal bool CleanupPending { get; }
    internal bool JournalActive { get; }
    internal string? Message { get; }
}

internal enum ConfigGenerationRecoveryState
{
    NothingToRecover,
    RolledBack,
    RolledForward,
    RolledBackAfterCommitFailure,
    Failed
}

internal sealed class ConfigGenerationRecoveryResult
{
    internal ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState state, string? message = null,
        Exception? exception = null, bool cleanupPending = false)
    {
        State = state;
        Message = message;
        Exception = exception;
        CleanupPending = cleanupPending;
    }

    internal ConfigGenerationRecoveryState State { get; }
    internal string? Message { get; }
    internal Exception? Exception { get; }
    /// <summary>恢复结果已经成立（旧代或新代已核验），但日志或事务目录未能清理，需要在下次入口重试。</summary>
    internal bool CleanupPending { get; }
}

internal enum ConfigGenerationTestPoint
{
    AfterJournalPrepared,
    AfterTargetReplaced,
    AfterJournalCommitted
}

internal sealed class ConfigGenerationSimulatedCrashException : Exception
{
    internal ConfigGenerationSimulatedCrashException(string message) : base(message)
    {
    }
}

/// <summary>
/// 四个配置文件的整代提交：先把新代和旧代备份完整写入同卷事务目录并落盘，再写 Prepared 日志；
/// 逐份原子替换后写 Committed 日志。冷启动时 Prepared 整代回旧，Committed 整代补齐新。
/// 提交点之前失败可整代回滚；越过提交点后只补齐新代并重试清理，绝不把已提交新代按未提交回滚。
/// 恢复与回滚在写任何目标前先只读核对全部所需文件和目标状态；遇到未知第三版本时先保存现场并停止自动覆盖。
/// </summary>
internal sealed class ConfigGenerationStore
{
    private const string JournalFileName = "journal.json";
    private const string StatePrepared = "Prepared";
    private const string StateCommitted = "Committed";

    private static readonly JsonSerializerOptions JournalJsonOptions = new() { WriteIndented = false };

    internal static Action<ConfigGenerationTestPoint, string>? TestFaultInjector { get; set; }

    /// <summary>仅测试：在删除日志或事务目录前调用，抛异常表示注入清理失败。</summary>
    internal static Action<string>? CleanupFaultInjector { get; set; }

    private readonly string _rootFull;
    private readonly string _transactionRootFull;
    private readonly string _journalFull;
    private List<string>? _cleanupBarrierPaths;

    internal ConfigGenerationStore(string dataRoot, string transactionDirectoryName = ".config-tx")
    {
        _rootFull = Path.GetFullPath(dataRoot);
        _transactionRootFull = Path.GetFullPath(Path.Combine(_rootFull, transactionDirectoryName));
        _journalFull = Path.Combine(_transactionRootFull, JournalFileName);
    }

    internal string TransactionRoot => _transactionRootFull;
    internal string JournalPath => _journalFull;

    internal ConfigGenerationCommitResult Commit(IReadOnlyList<ConfigGenerationFile> files)
    {
        if (files is null || files.Count == 0)
            throw new ArgumentException("整代提交至少需要一个配置文件。", nameof(files));

        // 与 ConfigureFileHelper 的普通写入共用同一协调器：先冻结这些目标并等在途普通写者排空，
        // 之后的自动保存不会在提交中途覆盖新代；冻结期间被拒绝的保存以异常回报，不静默当成功。
        using var generationFreeze = ConfigureFileHelper.FreezeWrites(
            files.Where(file => file is not null && !string.IsNullOrWhiteSpace(file.TargetPath)).Select(file => file.TargetPath));
        EnsurePreviousTransactionResolved();
        SetCleanupBarrierPaths(files.Select(file => Path.GetFullPath(file.TargetPath)));

        var id = Guid.NewGuid().ToString("N");
        var transactionDirectory = Path.Combine(_transactionRootFull, id);
        var newDirectory = Path.Combine(transactionDirectory, "new");
        var oldDirectory = Path.Combine(transactionDirectory, "old");
        var journal = new JournalDto { Version = 1, Id = id, State = StatePrepared };
        var journalWritten = false;

        // 第一阶段：可逆准备。只写事务目录，不触碰正式目标。
        try
        {
            Directory.CreateDirectory(newDirectory);
            Directory.CreateDirectory(oldDirectory);
            var seenTargets = new HashSet<string>(
                Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (file is null || file.Content is null)
                    throw new ArgumentException("整代提交包含空配置。", nameof(files));
                if (string.IsNullOrWhiteSpace(file.TargetPath))
                    throw new ArgumentException("整代提交包含空路径。", nameof(files));

                var targetFull = Path.GetFullPath(file.TargetPath);
                var relativeTarget = GetRelativePathUnderRoot(targetFull);
                if (!IsSafeRelativePath(relativeTarget))
                    throw new ArgumentException($"配置目标不在数据根目录内：{file.TargetPath}");
                if (!seenTargets.Add(relativeTarget))
                    throw new ArgumentException($"整代提交包含重复目标：{relativeTarget}");

                var stagedFull = Path.Combine(transactionDirectory, "new", i + ".bin");
                AtomicFileWriter.WriteAllBytes(stagedFull, file.Content, createBackup: false);

                var entry = new JournalEntryDto
                {
                    Target = relativeTarget,
                    Staged = "new/" + i + ".bin",
                    NewHash = ComputeHash(file.Content),
                    Existed = File.Exists(targetFull)
                };

                if (entry.Existed)
                {
                    var oldBytes = File.ReadAllBytes(targetFull);
                    var backupFull = Path.Combine(transactionDirectory, "old", i + ".bin");
                    AtomicFileWriter.WriteAllBytes(backupFull, oldBytes, createBackup: false);
                    entry.Backup = "old/" + i + ".bin";
                    entry.OldHash = ComputeHash(oldBytes);
                }

                journal.Entries.Add(entry);
            }

            WriteJournal(journal);
            journalWritten = true;
            TestFaultInjector?.Invoke(ConfigGenerationTestPoint.AfterJournalPrepared, transactionDirectory);
        }
        catch (ConfigGenerationSimulatedCrashException)
        {
            // 仅测试故障注入：模拟进程在写盘中途消失，保留日志与事务目录供 Recover 验证。
            throw;
        }
        catch (Exception exception)
        {
            if (journalWritten)
            {
                // 目标尚未改动；Prepared 日志即使清理失败，重放回滚也只会把仍是旧代的目标写回旧代，与对外结果一致。
                TryCleanup(transactionDirectory, out _);
            }
            else
            {
                TryCleanup(transactionDirectory, out _);
            }

            throw new ConfigGenerationCommitException(
                "准备配置代时失败，未替换任何正式配置文件。", exception, true, Array.Empty<Exception>());
        }

        // 第二阶段：替换正式目标。这里仍是提交点之前，失败时整代回滚。
        try
        {
            foreach (var entry in journal.Entries)
            {
                var targetFull = Path.Combine(_rootFull, entry.Target);
                var parent = Path.GetDirectoryName(targetFull);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                var newBytes = File.ReadAllBytes(Path.Combine(transactionDirectory, entry.Staged));
                if (!string.Equals(ComputeHash(newBytes), entry.NewHash, StringComparison.Ordinal))
                    throw new IOException($"暂存配置校验失败：{entry.Target}");
                // 备份之后、真正换入新代之前仍可能有普通外部程序落盘。只有目标仍为准备阶段的旧字节，
                // 或原本不存在的目标仍不存在，才允许替换；第三版本留给冲突保全，不能静默覆盖。
                AtomicFileWriter.WriteAllBytes(targetFull, newBytes, createBackup: true,
                    expectedCurrentHash: entry.Existed ? entry.OldHash : null, requireMissing: !entry.Existed);
                TestFaultInjector?.Invoke(ConfigGenerationTestPoint.AfterTargetReplaced, targetFull);
            }
        }
        catch (ConfigGenerationSimulatedCrashException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var rollbackErrors = new List<Exception>();
            TryRollback(journal, transactionDirectory, rollbackErrors);
            if (rollbackErrors.Count == 0)
            {
                // 清理失败也保持“已回滚”口径：磁盘日志仍为 Prepared，冷启动重放只会再次回到同一旧代。
                TryCleanup(transactionDirectory, out _);
                throw new ConfigGenerationCommitException(
                    "提交配置代失败，已整代回滚到原配置。", exception, true, rollbackErrors);
            }

            // 回滚也未完成：保留 Prepared 日志、旧代备份和暂存文件，下次入口按统一规则恢复。
            throw new ConfigGenerationCommitException(
                "提交配置代失败且回滚未完成，已保留恢复日志，请勿删除事务目录并重启应用。", exception, false,
                rollbackErrors);
        }

        // 第三阶段：持久化提交点。日志写入成功即视为已提交，之后只允许向前补齐和重试清理。
        journal.State = StateCommitted;
        try
        {
            WriteJournal(journal);
        }
        catch (Exception exception)
        {
            // 提交点日志没写成，磁盘仍是 Prepared；按未提交回滚旧代，与冷启动判定一致。
            var rollbackErrors = new List<Exception>();
            TryRollback(journal, transactionDirectory, rollbackErrors);
            if (rollbackErrors.Count == 0)
            {
                TryCleanup(transactionDirectory, out _);
                throw new ConfigGenerationCommitException(
                    "提交配置代失败，已整代回滚到原配置。", exception, true, rollbackErrors);
            }

            throw new ConfigGenerationCommitException(
                "提交配置代失败且回滚未完成，已保留恢复日志，请勿删除事务目录并重启应用。", exception, false,
                rollbackErrors);
        }

        TestFaultInjector?.Invoke(ConfigGenerationTestPoint.AfterJournalCommitted, transactionDirectory);

        // 第四阶段：提交后清理。无论清理成功与否，新代都已提交；清理失败只报告待重试，不能让调用者以为回滚了。
        // 提交点之后旧备份已不再需要；先删冗余材料，日志保留到最后，锁住暂存时仍可重试同一方向。
        var cleaned = TryCleanup(transactionDirectory, true, out var journalActive);
        return new ConfigGenerationCommitResult(true, !cleaned, journalActive,
            cleaned ? null : "配置新代已提交，但事务日志或目录尚未清理，将在下次恢复/提交入口重试。");
    }

    /// <summary>
    /// 开始新提交前必须先解决旧恢复日志。只有恢复成功且不再有活动日志才允许开始新提交；
    /// 清理持续失败时保留原日志与事务状态并拒绝覆盖。
    /// </summary>
    private void EnsurePreviousTransactionResolved()
    {
        if (!File.Exists(_journalFull))
            return;

        ConfigGenerationRecoveryResult recovery;
        try
        {
            recovery = Recover();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "存在未完成的配置代事务，自动恢复时发生异常；拒绝开始新提交并保留恢复现场。", exception);
        }

        if (recovery.State == ConfigGenerationRecoveryState.Failed)
        {
            throw new InvalidOperationException(
                "拒绝开始新提交：存在未完成的配置代事务且自动恢复失败，已保留恢复现场。" +
                (recovery.Message ?? string.Empty), recovery.Exception);
        }

        if (File.Exists(_journalFull))
        {
            throw new InvalidOperationException(
                "拒绝开始新提交：上一配置代已提交/已恢复，但仍存在活动恢复日志，清理尚未完成。" +
                (recovery.Message ?? string.Empty));
        }
    }

    internal ConfigGenerationRecoveryResult Recover()
    {
        if (!File.Exists(_journalFull))
        {
            ConfigureFileHelper.ReleaseCleanupWriteBarrier(_transactionRootFull);
            return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.NothingToRecover);
        }

        JournalDto? journal;
        try
        {
            journal = JsonSerializer.Deserialize<JournalDto>(File.ReadAllText(_journalFull), JournalJsonOptions);
        }
        catch (Exception exception)
        {
            return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.Failed,
                "配置代恢复日志无法读取，未修改任何配置文件。", exception);
        }

        if (journal is null || journal.Version != 1 || !IsSafeIdentifier(journal.Id) ||
            journal.Entries is null || journal.Entries.Count == 0 ||
            journal.State is not (StatePrepared or StateCommitted))
        {
            return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.Failed,
                "配置代恢复日志格式无效，未修改任何配置文件。");
        }

        var transactionDirectory = Path.Combine(_transactionRootFull, journal.Id);
        if (!ValidateJournal(journal, transactionDirectory, out var validationError))
        {
            return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.Failed, validationError);
        }

        if (journal.State == StateCommitted)
        {
            SetCleanupBarrierPaths(journal.Entries.Select(entry => Path.Combine(_rootFull, entry.Target)));
            ConfigureFileHelper.HoldCleanupWriteBarrier(_transactionRootFull, _cleanupBarrierPaths!);
            var forwardErrors = new List<Exception>();
            var conflict = false;
            if (TryRollForward(journal, transactionDirectory, forwardErrors, out conflict))
            {
                var cleaned = TryCleanup(transactionDirectory, true, out _);
                return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.RolledForward,
                    cleaned
                        ? "已把已提交的新配置代补齐到全部配置文件。"
                        : "已把已提交的新配置代补齐到全部配置文件；事务日志清理待重试。",
                    null, !cleaned);
            }

            if (conflict)
            {
                // 发现未知第三版本：现场已存入事务目录 conflicts，目标一个字节都不覆盖；保持 Committed 日志停止自动恢复。
                return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.Failed,
                    "检测到未知第三版本配置，已保存现场并停止自动覆盖；请人工核对后再恢复或重试。",
                    new AggregateException(forwardErrors));
            }

            // 提交点之后禁止偷偷退回旧代。全部目标已是新代时不会读取冗余暂存；真正混合代缺少/损坏关键暂存
            // 或暂时不可读都保持 Committed 方向与现场，修复材料/权限或等访问恢复后继续补齐同一新代。
            return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.Failed,
                "已提交的新配置代尚未在全部目标上确认；不会自动退回旧代，已保留 Committed 日志和现场，待暂存/权限/磁盘恢复后重试。",
                new AggregateException(forwardErrors));
        }

        SetCleanupBarrierPaths(journal.Entries.Select(entry => Path.Combine(_rootFull, entry.Target)));
        ConfigureFileHelper.HoldCleanupWriteBarrier(_transactionRootFull, _cleanupBarrierPaths!);
        var preparedRollbackErrors = new List<Exception>();
        if (TryRollback(journal, transactionDirectory, preparedRollbackErrors))
        {
            var cleaned = TryCleanup(transactionDirectory, out _);
            return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.RolledBack,
                cleaned
                    ? "上次配置提交未完成，已整代回退到最后一份完整旧配置。"
                    : "上次配置提交未完成，已整代回退到最后一份完整旧配置；事务日志清理待重试。",
                null, !cleaned);
        }

        return new ConfigGenerationRecoveryResult(ConfigGenerationRecoveryState.Failed,
            preparedRollbackErrors.Any(error => error.Message.Contains("第三版本"))
                ? "检测到未知第三版本配置，已保存现场并停止自动覆盖；请人工核对后再恢复或重试。"
                : "上次配置提交未完成且旧代回滚失败；已保留恢复日志，请检查磁盘后重试。",
            new AggregateException(preparedRollbackErrors));
    }

    private sealed class RollForwardPlan
    {
        internal JournalEntryDto Entry = null!;
        internal string TargetFull = "";
        internal byte[] NewBytes = null!;
        internal bool AlreadyNew;
        internal string? ExpectedCurrentHash;
        internal bool RequireMissing;
    }

    /// <summary>先只读核对所有暂存、备份与目标状态；任何未知第三版本都先保存到事务 conflict 目录再停止。成功后才逐项写入。</summary>
    private bool TryRollForward(JournalDto journal, string transactionDirectory, List<Exception> errors, out bool conflict)
    {
        conflict = false;
        var plans = new List<RollForwardPlan>();
        foreach (var entry in journal.Entries)
        {
            try
            {
                var targetFull = Path.Combine(_rootFull, entry.Target);
                var state = ClassifyTarget(targetFull, entry);
                if (state == TargetState.Other)
                {
                    conflict = true;
                    errors.Add(new IOException($"目标在恢复期间出现未知第三版本，拒绝自动覆盖：{entry.Target}"));
                    PreserveConflict(transactionDirectory, entry, targetFull, errors);
                    continue;
                }

                if (state == TargetState.New)
                {
                    // 已正式落下的新代不依赖冗余暂存。暂存缺失/损坏/被锁均不构成撤销已提交目标的理由。
                    plans.Add(new RollForwardPlan { Entry = entry, TargetFull = targetFull, NewBytes = Array.Empty<byte>(), AlreadyNew = true });
                    continue;
                }

                var stagedPath = Path.Combine(transactionDirectory, entry.Staged);
                if (!File.Exists(stagedPath))
                {
                    errors.Add(new IOException($"目标尚未达到已提交新代且暂存缺失，保留现场拒绝悄悄退代：{entry.Target}"));
                    continue;
                }

                var stagedBytes = File.ReadAllBytes(stagedPath);
                if (!string.Equals(ComputeHash(stagedBytes), entry.NewHash, StringComparison.Ordinal))
                {
                    errors.Add(new IOException($"目标尚未达到已提交新代且暂存校验失败，保留现场拒绝悄悄退代：{entry.Target}"));
                    continue;
                }

                plans.Add(new RollForwardPlan
                {
                    Entry = entry,
                    TargetFull = targetFull,
                    NewBytes = stagedBytes,
                    AlreadyNew = false,
                    // 分类到此步真正写入之间仍可能被外部改写：旧代只能换入新暂存，缺失目标只能由不带覆盖的移动创建。
                    ExpectedCurrentHash = state == TargetState.Old ? entry.OldHash : null,
                    RequireMissing = state == TargetState.Missing
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception);
            }
        }

        if (errors.Count > 0)
            return false;

        foreach (var plan in plans)
        {
            try
            {
                if (plan.AlreadyNew)
                    continue;
                var parent = Path.GetDirectoryName(plan.TargetFull);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                AtomicFileWriter.WriteAllBytes(plan.TargetFull, plan.NewBytes, createBackup: false,
                    plan.ExpectedCurrentHash, plan.RequireMissing);
            }
            catch (AtomicFileTargetChangedException exception)
            {
                conflict = true;
                errors.Add(exception);
                PreserveConflict(transactionDirectory, plan.Entry, plan.TargetFull, errors);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception);
            }
        }

        foreach (var plan in plans)
        {
            try
            {
                if (!File.Exists(plan.TargetFull) ||
                    !string.Equals(ComputeHash(File.ReadAllBytes(plan.TargetFull)), plan.Entry.NewHash, StringComparison.Ordinal))
                    errors.Add(new IOException($"补齐后的新配置代校验失败：{plan.Entry.Target}"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception);
            }
        }

        return errors.Count == 0;
    }

    private enum TargetState
    {
        Missing,
        Old,
        New,
        Other
    }

    private static TargetState ClassifyTarget(string targetFull, JournalEntryDto entry)
    {
        if (!File.Exists(targetFull))
            return TargetState.Missing;
        var hash = ComputeHash(File.ReadAllBytes(targetFull));
        if (string.Equals(hash, entry.NewHash, StringComparison.Ordinal))
            return TargetState.New;
        if (entry.Existed && string.Equals(hash, entry.OldHash, StringComparison.Ordinal))
            return TargetState.Old;
        return TargetState.Other;
    }

    /// <summary>把未知第三版本原样复制到事务目录的 conflicts 下并落盘；只新增现场副本，不覆盖目标。</summary>
    private static void PreserveConflict(string transactionDirectory, JournalEntryDto entry, string targetFull, List<Exception> errors)
    {
        try
        {
            if (!File.Exists(targetFull))
                return;
            var bytes = File.ReadAllBytes(targetFull);
            var conflictDirectory = Path.Combine(transactionDirectory, "conflicts");
            Directory.CreateDirectory(conflictDirectory);
            var safeName = entry.Target.Replace('/', '_').Replace('\\', '_');
            var path = Path.Combine(conflictDirectory, safeName + "." + ComputeHash(bytes).Substring(0, 16) + ".bin");
            var existing = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var same = existing is not null && existing.Length == bytes.Length;
            if (same)
            {
                for (var i = 0; i < bytes.Length; i++)
                {
                    if (existing![i] != bytes[i])
                    {
                        same = false;
                        break;
                    }
                }
            }
            if (!same)
                AtomicFileWriter.WriteAllBytes(path, bytes, createBackup: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add(new IOException("未知第三版本现场保存失败，已停止自动覆盖。", exception));
        }
    }

    /// <summary>
    /// 整代回滚。先只读核对全部旧备份与目标状态，任何一项不满足都不写任何目标；
    /// 目标只能是旧代、新代或缺失才会被恢复为旧代；未知第三版本先保存现场并停止覆盖。
    /// </summary>
    private bool TryRollback(JournalDto journal, string transactionDirectory, List<Exception> errors)
    {
        var plans = new List<(JournalEntryDto Entry, string TargetFull, byte[]? OldBytes, TargetState State)>();
        foreach (var entry in journal.Entries)
        {
            try
            {
                byte[]? oldBytes = null;
                if (entry.Existed)
                {
                    var backupFull = Path.Combine(transactionDirectory, entry.Backup);
                    if (!File.Exists(backupFull))
                    {
                        errors.Add(new IOException($"旧配置备份缺失：{entry.Target}"));
                        continue;
                    }

                    oldBytes = File.ReadAllBytes(backupFull);
                    if (!string.Equals(ComputeHash(oldBytes), entry.OldHash, StringComparison.Ordinal))
                    {
                        errors.Add(new IOException($"旧配置备份校验失败：{entry.Target}"));
                        continue;
                    }
                }

                var targetFull = Path.Combine(_rootFull, entry.Target);
                var state = ClassifyTarget(targetFull, entry);
                if (!entry.Existed && state == TargetState.Old)
                    state = TargetState.Other;
                if (state == TargetState.Other)
                {
                    errors.Add(new IOException($"目标在恢复期间出现未知第三版本，拒绝自动覆盖：{entry.Target}"));
                    PreserveConflict(transactionDirectory, entry, targetFull, errors);
                    continue;
                }

                plans.Add((entry, targetFull, oldBytes, state));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception);
            }
        }

        if (errors.Count > 0)
            return false;

        foreach (var plan in plans)
        {
            try
            {
                if (plan.Entry.Existed)
                {
                    if (plan.State == TargetState.Old)
                        continue;
                    var parent = Path.GetDirectoryName(plan.TargetFull);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    // 仍为新代的已存在目标可写回旧备份；被外部删掉的原目标只能无覆盖地重新创建，不能覆盖期间出现的第三版本。
                    AtomicFileWriter.WriteAllBytes(plan.TargetFull, plan.OldBytes!, createBackup: false,
                        plan.State == TargetState.New ? plan.Entry.NewHash : null, plan.State == TargetState.Missing);
                }
                else if (plan.State == TargetState.New)
                {
                    // 只有确认仍是要撤回的新代内容时才删除；期间被改成其它内容则保存现场并停止。
                    var current = File.ReadAllBytes(plan.TargetFull);
                    if (!string.Equals(ComputeHash(current), plan.Entry.NewHash, StringComparison.Ordinal))
                    {
                        errors.Add(new IOException($"回滚前目标被外部修改，已保存现场且未删除：{plan.Entry.Target}"));
                        PreserveConflict(transactionDirectory, plan.Entry, plan.TargetFull, errors);
                        continue;
                    }

                    // 仅删除仍与已核验新代哈希一致的目标；阶段窗口内出现的外部第三版本进入冲突保全，不能误删。
                    AtomicFileWriter.DeleteIfUnchanged(plan.TargetFull, plan.Entry.NewHash);
                }
            }
            catch (AtomicFileTargetChangedException exception)
            {
                errors.Add(exception);
                PreserveConflict(transactionDirectory, plan.Entry, plan.TargetFull, errors);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception);
            }
        }

        foreach (var plan in plans)
        {
            try
            {
                if (plan.Entry.Existed)
                {
                    if (!File.Exists(plan.TargetFull) ||
                        !string.Equals(ComputeHash(File.ReadAllBytes(plan.TargetFull)), plan.Entry.OldHash, StringComparison.Ordinal))
                        errors.Add(new IOException($"回滚后的旧配置校验失败：{plan.Entry.Target}"));
                }
                else if (File.Exists(plan.TargetFull))
                {
                    errors.Add(new IOException($"回滚后仍存在本不存在的目标：{plan.Entry.Target}"));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add(exception);
            }
        }

        return errors.Count == 0;
    }

    private void WriteJournal(JournalDto journal)
    {
        Directory.CreateDirectory(_transactionRootFull);
        var json = JsonSerializer.Serialize(journal, JournalJsonOptions);
        AtomicFileWriter.WriteAllText(_journalFull, json, createBackup: false);
    }

    /// <summary>删除日志与事务目录；任一步失败都抛出并由调用方转为“清理待重试”，绝不吞掉后误报已清理。</summary>
    private void Cleanup(string transactionDirectory, bool committed)
    {
        if (!committed)
        {
            // Prepared 只剩回滚/再回滚一条方向；先删日志，后续目录清理失败不会留下缺备份的 Prepared 日志。
            if (File.Exists(_journalFull))
            {
                CleanupFaultInjector?.Invoke(_journalFull);
                File.Delete(_journalFull);
            }
            if (Directory.Exists(transactionDirectory))
            {
                CleanupFaultInjector?.Invoke(transactionDirectory);
                Directory.Delete(transactionDirectory, true);
            }
            return;
        }

        // 日志最后删：只要还有活动事务，任何删除失败都必须能重试同一方向，不能先丢日志留下不可判定目录。
        if (Directory.Exists(transactionDirectory))
        {
            CleanupFaultInjector?.Invoke(transactionDirectory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(transactionDirectory))
            {
                if (string.Equals(Path.GetFullPath(entry), _journalFull,
                        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    continue;
                if (Directory.Exists(entry))
                    Directory.Delete(entry, true);
                else
                    File.Delete(entry);
            }
        }

        if (File.Exists(_journalFull))
        {
            CleanupFaultInjector?.Invoke(_journalFull);
            File.Delete(_journalFull);
        }

        if (Directory.Exists(transactionDirectory))
            Directory.Delete(transactionDirectory, false);
    }

    /// <summary>尝试清理并报告是否彻底完成；journalActive 表示仍有活动日志，不能开始覆盖同名日志的新提交。</summary>
    private bool TryCleanup(string transactionDirectory, out bool journalActive)
        => TryCleanup(transactionDirectory, false, out journalActive);

    private bool TryCleanup(string transactionDirectory, bool committed, out bool journalActive)
    {
        try
        {
            Cleanup(transactionDirectory, committed);
            journalActive = File.Exists(_journalFull);
            var done = !journalActive && !Directory.Exists(transactionDirectory);
            if (done || !journalActive)
                ConfigureFileHelper.ReleaseCleanupWriteBarrier(_transactionRootFull);
            return done;
        }
        catch
        {
            journalActive = File.Exists(_journalFull);
            if (journalActive && _cleanupBarrierPaths is not null)
                ConfigureFileHelper.HoldCleanupWriteBarrier(_transactionRootFull, _cleanupBarrierPaths);
            return false;
        }
    }

    private void SetCleanupBarrierPaths(IEnumerable<string> targetPaths)
    {
        if (_cleanupBarrierPaths is not null)
            ConfigureFileHelper.ReleaseCleanupWriteBarrier(_transactionRootFull);
        _cleanupBarrierPaths = targetPaths.Select(Path.GetFullPath).Distinct(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
    }

    private bool ValidateJournal(JournalDto journal, string transactionDirectory, out string? error)
    {
        error = null;
        if (!Directory.Exists(transactionDirectory))
        {
            error = "配置代恢复日志指向的事务目录不存在，未修改任何配置文件。";
            return false;
        }

        foreach (var entry in journal.Entries)
        {
            if (entry is null || !IsSafeRelativePath(entry.Target) ||
                !IsSafeRelativePath(entry.Staged) || !entry.Staged.StartsWith("new/", StringComparison.Ordinal) ||
                string.IsNullOrEmpty(entry.NewHash) ||
                (entry.Existed && (!IsSafeRelativePath(entry.Backup) ||
                                   !entry.Backup.StartsWith("old/", StringComparison.Ordinal) ||
                                   string.IsNullOrEmpty(entry.OldHash))))
            {
                error = "配置代恢复日志包含无效条目，未修改任何配置文件。";
                return false;
            }
        }

        return true;
    }

    private string GetRelativePathUnderRoot(string targetFull)
    {
        var root = _rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                   Path.DirectorySeparatorChar;
        var comparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!targetFull.StartsWith(root, comparison))
            return targetFull;
        return targetFull.Substring(root.Length);
    }

    private static bool IsSafeIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64)
            return false;
        foreach (var c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    private static bool IsSafeRelativePath(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            return false;
        var normalized = relative.Replace('\\', '/');
        if (normalized == ".." || normalized.StartsWith("../", StringComparison.Ordinal) ||
            normalized.Contains("/../") || normalized.EndsWith("/..", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static string ComputeHash(byte[] bytes)
    {
#if NET8_0_OR_GREATER
        return ToHex(SHA256.HashData(bytes));
#else
        using var sha = SHA256.Create();
        return ToHex(sha.ComputeHash(bytes));
#endif
    }

    private static string ToHex(byte[] hash)
    {
        var builder = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
            builder.Append(b.ToString("x2"));
        return builder.ToString();
    }

    private sealed class JournalDto
    {
        public int Version { get; set; }
        public string Id { get; set; } = "";
        public string State { get; set; } = "";
        public List<JournalEntryDto> Entries { get; set; } = new();
    }

    private sealed class JournalEntryDto
    {
        public string Target { get; set; } = "";
        public string Staged { get; set; } = "";
        public string Backup { get; set; } = "";
        public bool Existed { get; set; }
        public string NewHash { get; set; } = "";
        public string OldHash { get; set; } = "";
    }
}
