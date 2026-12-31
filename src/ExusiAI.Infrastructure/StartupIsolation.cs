using System.Security.Cryptography;
using System.Text;

namespace ExusiAI.Infrastructure;

/// <summary>
/// 数据根隔离策略的纯函数部分。Program 只负责在启动最早阶段调用这里并把结果落到进程环境；
/// 所有路径规范化和互斥名派生都在这里，便于在无 Avalonia 的测试中验证。
/// </summary>
public static class DataRootIsolation
{
    public const string EnvironmentVariable = "EXUSIAI_DATA_ROOT";
    public const string Option = "--data-root";
    public const string DefaultSingleInstanceMutexName = "ExusiAI.Desktop.Avalonia.SingleInstance";

    public const string Usage =
        "用法: ExusiAI [--data-root <路径>] [其他启动参数]\n" +
        "  --data-root <路径>  使用独立的数据目录；仅对当前进程及其子进程生效。\n" +
        "  未提供时沿用 EXUSIAI_DATA_ROOT，仍未设置时使用默认数据目录。\n";

    /// <summary>
    /// 得到用于真实 I/O 的稳定绝对路径（保留磁盘/调用者大小写）；互斥比较另用大小写折叠键。
    /// 对已存在的目录逐段解析符号链接/联接点；不存在的尾部只做词法规范化，绝不因别名搬迁数据。
    /// </summary>
    public static bool TryNormalizeDataRoot(string? path, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "数据根路径不能为空。";
            return false;
        }

        try
        {
            if (path.Contains('\0'))
            {
                throw new ArgumentException("路径包含空字符。");
            }

            var fullPath = Path.GetFullPath(path.Trim());
            fullPath = ResolveExistingAliases(fullPath);
            var root = Path.GetPathRoot(fullPath);
            if (root is not null && fullPath.Length > root.Length)
            {
                fullPath = Path.TrimEndingDirectorySeparator(fullPath);
            }

            normalized = fullPath;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException
                                              or UnauthorizedAccessException or System.Security.SecurityException)
        {
            error = $"数据根路径无效：{exception.Message}";
            return false;
        }
    }

    /// <summary>只读解析目录别名；解析失败保留词法路径，不创建目录、不写盘。</summary>
    private static string ResolveExistingAliases(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return fullPath;
        var relative = fullPath.Substring(root.Length);
        var current = root;
        foreach (var segment in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            if (Directory.Exists(candidate))
            {
                try
                {
                    var resolved = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is not null) candidate = resolved.FullName;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                {
                    // 某些重解析点不允许查询；继续按原路径访问，仍由单实例锁和文件锁保护。
                }
            }
            current = candidate;
        }
        return current;
    }

    /// <summary>默认根与显式指向默认根共用旧版固定锁；其他根按大小写折叠后的实际规范路径哈希。</summary>
    public static string GetDefaultDataRoot() => Path.GetFullPath(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExusiAI"));

    /// <summary>
    /// 仅解析显式的 --data-root &lt;path&gt;。参数对从转发参数中移除；没有该选项时原样返回。
    /// 缺值、重复、空值、非法路径和 --data-root=... 写法均失败，由 Program 打印用法后退出。
    /// </summary>
    public static bool TryParseArguments(
        string[] args,
        out string[] forwardedArguments,
        out string? normalizedDataRoot,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        var forwarded = new List<string>(args.Length);
        normalizedDataRoot = null;
        error = null;

        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            if (!string.Equals(argument, Option, StringComparison.Ordinal))
            {
                if (argument.StartsWith(Option + "=", StringComparison.Ordinal))
                {
                    forwardedArguments = Array.Empty<string>();
                    error = "--data-root 只接受 '--data-root <路径>' 写法。";
                    return false;
                }

                forwarded.Add(argument);
                continue;
            }

            if (normalizedDataRoot is not null)
            {
                forwardedArguments = Array.Empty<string>();
                error = "--data-root 只能提供一次。";
                return false;
            }

            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
            {
                forwardedArguments = Array.Empty<string>();
                error = "--data-root 缺少目录路径。";
                return false;
            }

            if (!TryNormalizeDataRoot(args[i + 1], out var normalized, out var pathError))
            {
                forwardedArguments = Array.Empty<string>();
                error = pathError;
                return false;
            }

            normalizedDataRoot = normalized;
            i++;
        }

        forwardedArguments = forwarded.ToArray();
        return true;
    }

    /// <summary>
    /// 默认（没有环境根）必须保持原互斥名；有数据根时用规范化路径的 SHA-256 派生。
    /// </summary>
    public static string GetSingleInstanceMutexName(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            return DefaultSingleInstanceMutexName;
        }

        if (!TryNormalizeDataRoot(dataRoot, out var normalized, out var error))
        {
            throw new ArgumentException(error, nameof(dataRoot));
        }

        // 真实路径保留大小写；互斥身份使用大小写折叠键。显式指向默认目录不得另开一把锁。
        var defaultRoot = GetDefaultDataRoot();
        TryNormalizeDataRoot(defaultRoot, out var defaultCanonical, out _);
        var comparison = OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        var defaultComparison = OperatingSystem.IsWindows() ? defaultCanonical.ToUpperInvariant() : defaultCanonical;
        if (string.Equals(comparison, defaultComparison, StringComparison.Ordinal)) return DefaultSingleInstanceMutexName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(comparison));
        return $"{DefaultSingleInstanceMutexName}.{Convert.ToHexString(hash)}";
    }
}

/// <summary>
/// 宿主的继任进程参数拼装。只保存上游 Restart 明确要求的新参数；-m/-r 与数据根是宿主附加项，
/// 每次重启重新从当前请求计算，不会把上一次启动的临时开关无限传播。
/// </summary>
public static class RestartCommandLine
{
    public static bool IsWaitMutexArgument(string argument) =>
        string.Equals(argument, "-m", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--waitMutex", StringComparison.OrdinalIgnoreCase);

    public static bool IsRecoveryArgument(string argument) =>
        string.Equals(argument, "-r", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--recovery", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 保留上游请求的参数与顺序；重复的等待/恢复开关收敛为第一次出现的那个，缺失时补一个 -m。
    /// 当前进程的规范化数据根会以唯一一对 --data-root 附加在末尾；没有数据根时不附加。
    /// </summary>
    public static string[] BuildSuccessorArguments(IEnumerable<string> requestedArguments, string? dataRoot)
    {
        ArgumentNullException.ThrowIfNull(requestedArguments);
        var requested = requestedArguments.ToArray();
        var result = new List<string>(requested.Length + 3);
        var hasWaitMutex = false;
        var hasRecovery = false;

        for (var i = 0; i < requested.Length; i++)
        {
            var argument = requested[i] ?? throw new ArgumentException("重启参数不能包含 null。", nameof(requestedArguments));
            if (string.Equals(argument, DataRootIsolation.Option, StringComparison.Ordinal))
            {
                // 数据根由宿主按当前进程的规范化值统一添加，不接受上游重启参数改写。
                if (i + 1 < requested.Length)
                {
                    i++;
                }

                continue;
            }

            if (argument.StartsWith(DataRootIsolation.Option + "=", StringComparison.Ordinal))
            {
                continue;
            }

            if (IsWaitMutexArgument(argument))
            {
                if (hasWaitMutex)
                {
                    continue;
                }

                hasWaitMutex = true;
            }
            else if (IsRecoveryArgument(argument))
            {
                if (hasRecovery)
                {
                    continue;
                }

                hasRecovery = true;
            }

            result.Add(argument);
        }

        if (!hasWaitMutex)
        {
            result.Add("-m");
        }

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            if (!DataRootIsolation.TryNormalizeDataRoot(dataRoot, out var normalized, out var error))
            {
                throw new ArgumentException(error, nameof(dataRoot));
            }

            result.Add(DataRootIsolation.Option);
            result.Add(normalized);
        }

        return result.ToArray();
    }
}
