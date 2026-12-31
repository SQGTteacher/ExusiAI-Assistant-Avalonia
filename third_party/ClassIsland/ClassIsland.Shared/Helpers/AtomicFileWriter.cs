using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClassIsland.Shared.Helpers;

internal enum AtomicWriteStage
{
    BeforeWrite,
    AfterWriteBeforeWriterFlush,
    AfterWriterFlush,
    AfterFileFlush,
    AfterCloseBeforeVerify,
    AfterVerifyBeforeReplace,
    BeforeReplace,
    BeforeDelete,
    BeforeDeleteCommit,
    DuringDeleteLockedCommit
}

/// <summary>带前置条件的整代写入在替换前发现目标被外部修改、删除或创建；恢复器据此保全冲突现场。</summary>
internal sealed class AtomicFileTargetChangedException : IOException
{
    internal AtomicFileTargetChangedException(string message) : base(message)
    {
    }
}

/// <summary>
/// 单文件原子写入：先写同目录唯一临时文件并落盘、校验，再原子替换目标。
/// 任何失败都保留原目标；首次写入不覆盖已存在的目标。
/// </summary>
internal static class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly bool CaseInsensitivePaths = Path.DirectorySeparatorChar == '\\';
    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(CaseInsensitivePaths ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static Action<AtomicWriteStage, string>? FaultInjector { get; set; }

    internal static void WriteAllText(string path, string content, bool createBackup)
        => WriteAllBytes(path, Utf8NoBom.GetBytes(content), createBackup);

    internal static void WriteAllBytes(string path, byte[] content, bool createBackup)
        => WriteAllBytes(path, content, createBackup, expectedCurrentHash: null, requireMissing: false);

    /// <summary>整代提交在真正替换前核对准备阶段的旧哈希或“原本不存在”；普通单档写入不传前置条件。</summary>
    internal static void WriteAllBytes(string path, byte[] content, bool createBackup, string? expectedCurrentHash, bool requireMissing)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("配置文件路径不能为空。", nameof(path));
        if (content is null)
            throw new ArgumentNullException(nameof(content));
        if (expectedCurrentHash is not null && requireMissing)
            throw new ArgumentException("不能同时要求目标存在且不存在。", nameof(expectedCurrentHash));

        var fullPath = Path.GetFullPath(path);
        var gate = PathLocks.GetOrAdd(fullPath, static _ => new object());
        lock (gate)
        {
            WriteCore(fullPath, content, createBackup, expectedCurrentHash, requireMissing);
        }
    }

    private static void WriteCore(string fullPath, byte[] content, bool createBackup, string? expectedCurrentHash, bool requireMissing)
    {
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            throw new DirectoryNotFoundException($"配置目录不存在：{directory}");
        if (requireMissing && File.Exists(fullPath))
            throw new AtomicFileTargetChangedException($"配置目标原本不存在，替换前已被外部创建；拒绝覆盖第三版本：{fullPath}");
        if (expectedCurrentHash is not null && !HashMatchesExpected(fullPath, expectedCurrentHash))
            throw new AtomicFileTargetChangedException($"配置目标在替换前已被外部修改或删除，出现未知第三版本，已拒绝覆盖：{fullPath}");

        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var replaced = false;
        var text = Utf8NoBom.GetString(content);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom, 4096, leaveOpen: true))
            {
                Fault(AtomicWriteStage.BeforeWrite, tempPath);
                writer.Write(text);
                Fault(AtomicWriteStage.AfterWriteBeforeWriterFlush, tempPath);
                writer.Flush();
                Fault(AtomicWriteStage.AfterWriterFlush, tempPath);
                stream.Flush(true);
                Fault(AtomicWriteStage.AfterFileFlush, tempPath);
            }

            Fault(AtomicWriteStage.AfterCloseBeforeVerify, tempPath);
            var written = File.ReadAllBytes(tempPath);
            if (written.Length != content.Length || !HashEquals(written, content))
                throw new IOException("配置临时文件校验失败，未替换原配置文件。");
            Fault(AtomicWriteStage.AfterVerifyBeforeReplace, tempPath);

            if (!File.Exists(fullPath) && expectedCurrentHash is null && !requireMissing)
            {
                try
                {
                    File.Move(tempPath, fullPath);
                    replaced = true;
                    return;
                }
                catch (IOException) when (File.Exists(fullPath))
                {
                    // 另一个写者刚刚创建了目标，按已有目标继续原子替换。
                }
            }

            Fault(AtomicWriteStage.BeforeReplace, fullPath);
            // 写临时文件和钩子都可能耗时；在真正替换前再核对一次。文件系统没有通用原子 CAS，
            // 这能检出到此刻为止的第三版本，不把检查与外部并发写入宣称为不可分割。
            if (requireMissing && File.Exists(fullPath))
                throw new AtomicFileTargetChangedException($"配置目标原本不存在，替换前已被外部创建；拒绝覆盖第三版本：{fullPath}");
            if (expectedCurrentHash is not null && !HashMatchesExpected(fullPath, expectedCurrentHash))
                throw new AtomicFileTargetChangedException($"配置目标在替换前已被外部修改或删除，出现未知第三版本，已拒绝覆盖：{fullPath}");
            if (requireMissing)
            {
                // 不带 overwrite 的移动本身也拒绝覆盖检查之后刚出现的同名目标。
                File.Move(tempPath, fullPath);
                replaced = true;
                return;
            }
            string? backupPath = null;
            if (createBackup)
            {
                var candidate = fullPath + ".bak";
                var canUseBackup = !File.Exists(candidate) || !IsReadOnly(candidate);
                // 只有在旧主档仍是可读 JSON 时才让它覆盖上一份可读备份。
                if (canUseBackup && IsReadableJson(fullPath))
                    backupPath = candidate;
            }

            File.Replace(tempPath, fullPath, backupPath, ignoreMetadataErrors: true);
            replaced = true;
        }
        finally
        {
            if (!replaced)
                TryDelete(tempPath);
        }
    }

    private static void Fault(AtomicWriteStage stage, string path) => FaultInjector?.Invoke(stage, path);

    private static bool IsReadOnly(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReadableJson(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
                return false;
            using var document = JsonDocument.Parse(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HashEquals(byte[] left, byte[] right)
    {
#if NET8_0_OR_GREATER
        var leftHash = SHA256.HashData(left);
        var rightHash = SHA256.HashData(right);
#else
        using var sha = SHA256.Create();
        var leftHash = sha.ComputeHash(left);
        var rightHash = sha.ComputeHash(right);
#endif
        if (leftHash.Length != rightHash.Length)
            return false;
        for (var i = 0; i < leftHash.Length; i++)
        {
            if (leftHash[i] != rightHash[i])
                return false;
        }
        return true;
    }

    /// <summary>仅当目标仍与期望哈希一致时才删除；外部修改/删除或期间出现第三版本时抛出冲突，不删除任何字节。</summary>
    internal static void DeleteIfUnchanged(string path, string expectedHash)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("配置文件路径不能为空。", nameof(path));
        if (string.IsNullOrEmpty(expectedHash))
            throw new ArgumentException("期望哈希不能为空。", nameof(expectedHash));
        var fullPath = Path.GetFullPath(path);
        var gate = PathLocks.GetOrAdd(fullPath, static _ => new object());
        lock (gate)
        {
            if (!HashMatchesExpected(fullPath, expectedHash))
                throw new AtomicFileTargetChangedException($"回滚待删除目标已不是已核验的新代，出现未知第三版本，拒绝删除：{fullPath}");
            Fault(AtomicWriteStage.BeforeDelete, fullPath);
            // 阶段钩子与实际删除之间仍可能有外部写者；删除前再次核对。通用文件系统没有按内容条件删除的系统调用，
            // 这不宣称是不可分割的CAS，只保证到这个核对点为止的第三版本不会被本次删除。
            if (!HashMatchesExpected(fullPath, expectedHash))
                throw new AtomicFileTargetChangedException($"回滚删除前目标已被外部修改或删除，出现未知第三版本，拒绝删除：{fullPath}");
            Fault(AtomicWriteStage.BeforeDeleteCommit, fullPath);
            if (CaseInsensitivePaths)
            {
                DeleteIfUnchangedOnWindows(fullPath, expectedHash);
                return;
            }
            Fault(AtomicWriteStage.DuringDeleteLockedCommit, fullPath);
            File.Delete(fullPath);
        }
    }

    private const uint DeleteAccess = 0x00010000;
    private const uint GenericRead = 0x80000000;
    private const uint ShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint AttributeNormal = 0x00000080;
    private const int FileDispositionInfo = 4;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileAttributeTagInfo = 9;
    private const uint AttributeReparsePoint = 0x00000400;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinFileDispositionInfoData
    {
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

    private static void DeleteIfUnchangedOnWindows(string path, string expectedHash)
    {
        // 必须打开目录项本身；未带此标志会跟随符号链接，把包外目标当成待删对象。
        using var handle = CreateFileW(path, GenericRead | DeleteAccess, ShareRead, IntPtr.Zero, OpenExisting, AttributeNormal | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"无法取得回滚待删除目标的锁定句柄，Win32Error={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}：{path}");
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var tag, (uint)System.Runtime.InteropServices.Marshal.SizeOf<WinFileAttributeTagInfo>()))
            throw new IOException($"无法读取回滚待删除目标的句柄属性，Win32Error={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}：{path}");
        if ((tag.FileAttributes & AttributeReparsePoint) != 0)
            throw new AtomicFileTargetChangedException($"回滚删除提交时目标变为重解析点，拒绝沿链接删除：{path}");
        using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        string actual;
#if NET8_0_OR_GREATER
        actual = Convert.ToHexString(SHA256.HashData(stream));
#else
        using (var sha = SHA256.Create())
            actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
#endif
        if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new AtomicFileTargetChangedException($"回滚删除提交时目标已不是已核验的新代，出现未知第三版本，拒绝删除：{path}");
        Fault(AtomicWriteStage.DuringDeleteLockedCommit, path);
        var disposition = new WinFileDispositionInfoData { DeleteFile = 1 };
        var size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WinFileDispositionInfoData>();
        if (!SetFileInformationByHandle(stream.SafeFileHandle, FileDispositionInfo, ref disposition, size))
            throw new IOException($"无法提交回滚条件删除，Win32Error={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}：{path}");
        // 删除标记针对已核验的同一文件对象；释放最后一个句柄时目录项才移除，外层未替换路径。
    }

    private static bool HashMatchesExpected(string path, string expectedHash)
    {
        if (!File.Exists(path))
            return false;
        var bytes = File.ReadAllBytes(path);
#if NET8_0_OR_GREATER
        var actual = Convert.ToHexString(SHA256.HashData(bytes));
#else
        using var sha = SHA256.Create();
        var actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty);
#endif
        return string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不能掩盖原始错误，也不能扩大成删除目标文件。
        }
    }
}
