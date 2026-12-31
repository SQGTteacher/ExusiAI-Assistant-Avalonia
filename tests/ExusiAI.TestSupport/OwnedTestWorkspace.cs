using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExusiAI.TestSupport;

/// <summary>
/// 父进程/测试自行创建且可销毁的工作区。每个正例一个随机根；链接、目标和备份都在同一根内。
/// Adopt 在独占认领前只读核对独立运行根、固定清单位置、清单格式/日期/角色/槽位及真实标记；
/// Create 自建同样写入唯一标记和独占认领凭据。Release 在摘除或删除任何子项前复核根、受控父级、标记和本次凭据；
/// 核验失败就停止本对象的释放并保留槽位现场，同时只向父进程指定的运行根外证据目录写脱敏拒绝记录；
/// 父进程仍是其运行根的所有者，核验自身根后可以清理槽位。只约束本对象，不声称跨实例/跨进程目录互斥。
/// </summary>
public sealed class OwnedTestWorkspace : IDisposable
{
    public const string PreparedPoolEnvironmentVariable = "EXUSIAI_R81_NTFS_POOL";
    public const string IndependentRunRootEnvironmentVariable = "EXUSIAI_R81_RUN_ROOT";
    public const string RunDateEnvironmentVariable = "EXUSIAI_R81_RUN_DATE";
    public const string OwnershipDiagnosticsEnvironmentVariable = "EXUSIAI_R81_OWNERSHIP_DIAGNOSTICS";
    public const string RunIdEnvironmentVariable = "EXUSIAI_R81_RUN_ID";
    public const string RefusalFilePrefix = "ownership-refusal-";
    public const string MarkerFileName = ".exusi-owned.json";
    public const string ClaimFileName = ".exusi-claim";
    private const int MarkerFormatVersion = 1;
    private const int MaxOwnershipJsonBytes = 64 * 1024;
    private readonly string expectedOwner;
    private readonly string expectedRole;
    private readonly string? parentRunRoot;
    private readonly string? fixturesDirectory;
    private readonly string claimToken;
    private int released;
    public string Root { get; }
    public Guid OwnershipNonce { get; private set; }
    public DateOnly OldDate { get; private set; }
    public string MarkerPath => Path.Combine(Root, MarkerFileName);
    public string ClaimPath => Path.Combine(Root, ClaimFileName);
    public bool OwnsNothingForTests => Volatile.Read(ref released) == 1 && !EntryPresent(Root);

    private OwnedTestWorkspace(string root, string owner, string role, string? runRoot, string? fixtures,
        Guid nonce, DateOnly oldDate, string claimToken)
    {
        Root = root;
        expectedOwner = owner;
        expectedRole = role;
        parentRunRoot = runRoot;
        fixturesDirectory = fixtures;
        OwnershipNonce = nonce;
        OldDate = oldDate;
        this.claimToken = claimToken;
    }

    /// <summary>认领父进程 runner 的一次性随机槽位；任何字段不符都在创建认领凭据前拒绝。</summary>
    public static OwnedTestWorkspace Adopt(string role)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("真实NTFS专项仅Windows执行");
        string manifestPath, runRoot;
        try
        {
            manifestPath = Environment.GetEnvironmentVariable(PreparedPoolEnvironmentVariable) ?? string.Empty;
            runRoot = Environment.GetEnvironmentVariable(IndependentRunRootEnvironmentVariable) ?? string.Empty;
            var runDateText = Environment.GetEnvironmentVariable(RunDateEnvironmentVariable) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(role)) throw new InvalidOperationException("未指定要认领的夹具角色。");
            if (string.IsNullOrWhiteSpace(manifestPath) || string.IsNullOrWhiteSpace(runRoot))
                throw new InvalidOperationException("缺少父进程独立运行根或清单路径；请用仓库 node scripts/run-tests.mjs 运行。");
            if (!Path.IsPathFullyQualified(runRoot) || !Path.IsPathFullyQualified(manifestPath))
                throw new InvalidOperationException("父进程运行根和清单路径必须是独立传入的完整路径。");
            runRoot = Path.GetFullPath(runRoot);
            manifestPath = Path.GetFullPath(manifestPath);
            if (!DateOnly.TryParseExact(runDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var runDate)
                || !string.Equals(runDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), runDateText, StringComparison.Ordinal))
                throw new InvalidOperationException("父进程传入的业务日期不是有效的 yyyy-MM-dd。");
            VerifyOrdinaryDirectory(runRoot, "父进程独立运行根");
            var expectedManifest = Path.Combine(runRoot, "ntfs-pool.json");
            if (!string.Equals(manifestPath, expectedManifest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("清单不在独立运行根的固定位置 ntfs-pool.json。");
            var fixtures = Path.Combine(runRoot, "fixtures");
            VerifyOrdinaryDirectory(fixtures, "受控 fixtures 父目录");
            using var document = ReadOwnershipJson(manifestPath);
            var rootElement = document.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object
                || !rootElement.TryGetProperty("formatVersion", out var format) || format.ValueKind != JsonValueKind.Number
                || !format.TryGetInt32(out var formatVersion) || formatVersion != MarkerFormatVersion)
                throw new InvalidOperationException("夹具清单格式版本不受支持。");
            var manifestRootText = RequireString(rootElement, "runRoot");
            if (!Path.IsPathFullyQualified(manifestRootText)
                || !string.Equals(Path.GetFullPath(manifestRootText), runRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("清单自报运行根与父进程独立传入的根不一致。");
            if (!string.Equals(RequireString(rootElement, "runDate"), runDateText, StringComparison.Ordinal))
                throw new InvalidOperationException("清单业务日期与父进程独立传入日期不一致。");
            if (!rootElement.TryGetProperty("slots", out var slotsElement) || slotsElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("夹具清单缺少槽位数组。");

            var slots = new List<PreparedSlot>();
            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenNonces = new HashSet<Guid>();
            var seenLeaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var slot in slotsElement.EnumerateArray())
            {
                if (slot.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("夹具槽位不是对象。");
                var slotRole = RequireString(slot, "role");
                if (slotRole.Length is < 1 or > 64 || !slotRole.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                    throw new InvalidOperationException("夹具角色格式无效。");
                var rootText = RequireString(slot, "root");
                if (!Path.IsPathFullyQualified(rootText)) throw new InvalidOperationException("槽位根不是完整路径。");
                var slotRoot = Path.GetFullPath(rootText);
                var leaf = Path.GetFileName(slotRoot);
                var expectedLeafPrefix = slotRole + "-";
                var fixturesFull = fixtures;
                if (!string.Equals(Path.GetDirectoryName(slotRoot), fixturesFull, StringComparison.OrdinalIgnoreCase)
                    || !leaf.StartsWith(expectedLeafPrefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(leaf[expectedLeafPrefix.Length..], "D", out _))
                    throw new InvalidOperationException("槽位根不在受控 fixtures 下，或随机角色目录名与清单不一致。");
                if (!Guid.TryParseExact(RequireString(slot, "nonce"), "D", out var slotNonce))
                    throw new InvalidOperationException("槽位随机所有权 nonce 格式无效。");
                var oldDateText = RequireString(slot, "oldDate");
                if (!DateOnly.TryParseExact(oldDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var oldDate)
                    || !string.Equals(oldDateText, runDateText, StringComparison.Ordinal))
                    throw new InvalidOperationException("槽位业务日期无效或与清单日期不一致。");
                if (!seenRoots.Add(slotRoot) || !seenNonces.Add(slotNonce) || !seenLeaves.Add(leaf))
                    throw new InvalidOperationException("夹具清单包含重复根、随机目录或所有权 nonce。");
                slots.Add(new PreparedSlot(slotRole, slotRoot, slotNonce, oldDate));
            }
            if (slots.Count == 0) throw new InvalidOperationException("夹具清单没有任何槽位。");

            foreach (var slot in slots.Where(slot => string.Equals(slot.Role, role, StringComparison.Ordinal)))
            {
                // 已由前一个用例安全释放的槽位只跳过；仍存在的槽位必须在写认领前完成全部只读核验。
                if (!EntryPresent(slot.Root)) continue;
                VerifyOrdinaryDirectory(slot.Root, "槽位根");
                VerifyParentRunRootStillOwned(runRoot, fixtures);
                var marker = ReadMarker(slot.Root);
                if (marker.FormatVersion != MarkerFormatVersion || !string.Equals(marker.Owner, "r81-parent-runner", StringComparison.Ordinal)
                    || !string.Equals(marker.Role, role, StringComparison.Ordinal)
                    || !string.Equals(marker.Root, slot.Root, StringComparison.OrdinalIgnoreCase)
                    || marker.Nonce != slot.Nonce || marker.OldDate != slot.OldDate)
                    throw new InvalidOperationException("槽位标记的 owner、root、nonce、角色或日期与父进程清单不一致。");
                var claimPath = Path.Combine(slot.Root, ClaimFileName);
                if (EntryPresent(claimPath)) continue;
                var token = Guid.NewGuid().ToString("N");
                try { WriteExclusiveJson(claimPath, ClaimJson(slot.Root, slot.Nonce, token)); }
                catch (IOException) when (EntryPresent(claimPath)) { continue; }
                catch (IOException exception)
                {
                    throw new InvalidOperationException("无法独占创建槽位认领凭据；未认领该槽位。", exception);
                }
                return new OwnedTestWorkspace(slot.Root, "r81-parent-runner", role, runRoot, fixtures,
                    slot.Nonce, slot.OldDate, token);
            }
            throw new InvalidOperationException("本轮父进程预建的 " + role + " 夹具不存在、已被认领或不合所有权清单；不得跨运行复用，重跑仓库测试入口。");
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or FormatException or NotSupportedException or System.Security.SecurityException)
        {
            throw new InvalidOperationException("拒绝认领夹具：清单或标记缺失、不可读或格式异常，未创建认领凭据。", exception);
        }
    }

    private static void VerifyParentRunRootStillOwned(string runRoot, string fixtures)
    {
        VerifyOrdinaryDirectory(runRoot, "父进程独立运行根");
        VerifyOrdinaryDirectory(fixtures, "受控 fixtures 父目录");
    }

    public static OwnedTestWorkspace Create(string purpose)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("真实NTFS符号链接专项不能在当前平台创建；该测试不应被执行。");
        var safe = new string(purpose.Where(char.IsLetterOrDigit).ToArray());
        if (safe.Length == 0) safe = "owned";
        var tempParent = Path.GetFullPath(Path.GetTempPath());
        VerifyOrdinaryDirectory(tempParent, "测试临时父目录");
        var root = Path.Combine(tempParent, "exusi-r81-" + safe + "-" + Guid.NewGuid().ToString("N"));
        var nonce = Guid.NewGuid();
        var oldDate = DateOnly.FromDateTime(DateTime.Today).AddDays(-400);
        var token = Guid.NewGuid().ToString("N");
        var workspace = new OwnedTestWorkspace(root, "r81-fixture", safe, null, null, nonce, oldDate, token);
        try
        {
            Directory.CreateDirectory(root);
            VerifyOrdinaryDirectory(root, "新建工作区根");
            File.WriteAllText(workspace.MarkerPath, MarkerJson(workspace), new UTF8Encoding(false));
            WriteExclusiveJson(workspace.ClaimPath, ClaimJson(root, nonce, token));
            return workspace;
        }
        catch
        {
            CleanupAbortedFreshCreation(root, workspace.MarkerPath, workspace.ClaimPath);
            throw;
        }
    }

    private static void CleanupAbortedFreshCreation(string root, string markerPath, string claimPath)
    {
        try
        {
            if (!EntryPresent(root) || !IsOrdinaryDirectoryPath(root)) return;
            foreach (var path in new[] { markerPath, claimPath })
            {
                if (!EntryPresent(path)) continue;
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return;
            }
            if (EntryPresent(markerPath)) File.Delete(markerPath);
            if (EntryPresent(claimPath)) File.Delete(claimPath);
            if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root, recursive: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public string Resolve(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new ArgumentException("只接受工作区内相对路径", nameof(relative));
        var full = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("路径逃逸自有工作区", nameof(relative));
        return full;
    }

    public string EnsureDirectory(string relative)
    {
        var full = Resolve(relative);
        Directory.CreateDirectory(full);
        return full;
    }

    public string WriteFile(string relative, string content) => WriteBytes(relative, Encoding.UTF8.GetBytes(content));

    public string WriteBytes(string relative, byte[] bytes)
    {
        var full = Resolve(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        return full;
    }

    /// <summary>真实 NTFS 文件符号链接；候选与目标均为本工作区自有普通文件，绝不以复制普通文件冒充。</summary>
    public string CreateFileSymlink(string relativeLink, string relativeTarget)
    {
        var link = Resolve(relativeLink);
        var target = Resolve(relativeTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!File.Exists(target)) throw new FileNotFoundException("自有链接目标必须先由本工作区创建", target);
        try
        {
            RunLinkCreator("file", link, target);
            var attrs = File.GetAttributes(link);
            if ((attrs & FileAttributes.ReparsePoint) == 0 || (attrs & FileAttributes.Directory) != 0)
                throw new IOException("创建后不是真实文件符号链接：" + link);
            var info = new FileInfo(link);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: false)?.FullName;
            if (resolved is null || !string.Equals(NormalizeTarget(resolved), target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("新建文件符号链接目标与自有目标不一致：" + link);
            return link;
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>真实 NTFS 目录 junction（由 Node/libuv 或 Windows 创建，目标与链接均在自有根内）。</summary>
    public string CreateJunction(string relativeLink, string relativeTarget, bool failAfterCreateForTest = false)
    {
        var link = Resolve(relativeLink);
        var target = EnsureDirectory(relativeTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try
        {
            RunLinkCreator("junction", link, target);
            var attrs = File.GetAttributes(link);
            if ((attrs & FileAttributes.ReparsePoint) == 0 || (attrs & FileAttributes.Directory) == 0)
                throw new IOException("创建后不是真实目录重解析点：" + link);
            var raw = new DirectoryInfo(link).LinkTarget ?? string.Empty;
            if (raw.StartsWith("Global\\", StringComparison.OrdinalIgnoreCase)) raw = raw.Substring(7);
            if (raw.Length == 0 || !string.Equals(NormalizeTarget(raw), target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("新建junction目标与自有目标不一致：" + link + " expected=[" + target + "] raw=[" + new DirectoryInfo(link).LinkTarget + "]");
            if (failAfterCreateForTest)
                throw new IOException("fixture simulated creation failure after junction was attached");
            return link;
        }
        catch
        {
            Release();
            throw;
        }
    }

    private static string NormalizeTarget(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full.Substring(4) : full;
    }

    private static void RunLinkCreator(string kind, string link, string target)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "create-owned-link.cjs");
        if (!File.Exists(helper)) throw new IOException("缺少真实NTFS链接创建助手：" + helper);
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(helper); start.ArgumentList.Add(kind); start.ArgumentList.Add(link); start.ArgumentList.Add(target);
        using var process = Process.Start(start) ?? throw new IOException("无法启动Node链接创建助手");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(10000) || process.ExitCode != 0)
            throw new IOException("在自有根创建真实NTFS " + kind + "失败 exit=" + process.ExitCode + "：" + error + output);
    }

    private static string MarkerJson(OwnedTestWorkspace workspace) => JsonSerializer.Serialize(new
    {
        formatVersion = MarkerFormatVersion,
        owner = workspace.expectedOwner,
        role = workspace.expectedRole,
        root = workspace.Root,
        nonce = workspace.OwnershipNonce.ToString("D"),
        oldDate = workspace.OldDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    });

    private static string ClaimJson(string root, Guid nonce, string token) => JsonSerializer.Serialize(new
    {
        formatVersion = MarkerFormatVersion,
        owner = "r81-test-workspace",
        root,
        nonce = nonce.ToString("D"),
        token,
    });

    private sealed record PreparedSlot(string Role, string Root, Guid Nonce, DateOnly OldDate);
    private sealed record OwnershipMarker(int FormatVersion, string Owner, string Role, string Root, Guid Nonce, DateOnly OldDate);

    private static string RequireString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("所有权 JSON 缺少字符串字段 " + name + "。");
        return value.GetString() ?? throw new InvalidOperationException("所有权 JSON 字段为空 " + name + "。");
    }

    private static JsonDocument ReadOwnershipJson(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidOperationException("所有权文件不是普通真实文件：" + path);
            var info = new FileInfo(path);
            if (info.Length > MaxOwnershipJsonBytes) throw new InvalidOperationException("所有权 JSON 超出大小上限：" + path);
            return JsonDocument.Parse(File.ReadAllBytes(path));
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or System.Security.SecurityException)
        {
            throw new InvalidOperationException("所有权 JSON 缺失、不可读或格式异常：" + path, exception);
        }
    }

    private static OwnershipMarker ReadMarker(string root)
    {
        using var document = ReadOwnershipJson(Path.Combine(root, MarkerFileName));
        var element = document.RootElement;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("formatVersion", out var format) || format.ValueKind != JsonValueKind.Number
            || !format.TryGetInt32(out var version))
            throw new InvalidOperationException("工作区标记格式异常。");
        var storedRoot = RequireString(element, "root");
        if (!Path.IsPathFullyQualified(storedRoot) || !string.Equals(Path.GetFullPath(storedRoot), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("工作区标记自报根与受控根不一致。");
        if (!Guid.TryParseExact(RequireString(element, "nonce"), "D", out var nonce))
            throw new InvalidOperationException("工作区标记 nonce 格式无效。");
        var oldDateText = RequireString(element, "oldDate");
        if (!DateOnly.TryParseExact(oldDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var oldDate))
            throw new InvalidOperationException("工作区标记业务日期无效。");
        return new(version, RequireString(element, "owner"), RequireString(element, "role"), Path.GetFullPath(storedRoot), nonce, oldDate);
    }

    private static void VerifyClaim(string claimPath, string root, Guid nonce, string expectedToken)
    {
        using var document = ReadOwnershipJson(claimPath);
        var element = document.RootElement;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("formatVersion", out var format) || format.ValueKind != JsonValueKind.Number
            || !format.TryGetInt32(out var version) || version != MarkerFormatVersion
            || !string.Equals(RequireString(element, "owner"), "r81-test-workspace", StringComparison.Ordinal)
            || !string.Equals(RequireString(element, "root"), root, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(RequireString(element, "nonce"), "D", out var storedNonce) || storedNonce != nonce
            || !string.Equals(RequireString(element, "token"), expectedToken, StringComparison.Ordinal))
            throw new InvalidOperationException("认领凭据缺失、被替换或不属于本次工作区实例。");
    }

    private static void WriteExclusiveJson(string path, string json)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var bytes = Encoding.UTF8.GetBytes(json);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static bool EntryPresent(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool IsOrdinaryDirectoryPath(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static void VerifyOrdinaryDirectory(string path, string description)
    {
        if (!Directory.Exists(path) || !IsOrdinaryDirectoryPath(path))
            throw new InvalidOperationException(description + "缺失、不是目录或为重解析点：" + path);
    }

    private void VerifyOwnershipForRelease()
    {
        if (!Path.IsPathFullyQualified(Root)) throw new InvalidOperationException("记录的工作区根不是完整路径。");
        VerifyOrdinaryDirectory(Root, "待释放工作区根");
        var parent = Path.GetDirectoryName(Root) ?? throw new InvalidOperationException("工作区根没有受控父目录。");
        VerifyOrdinaryDirectory(parent, "待释放工作区受控父目录");
        if (parentRunRoot is not null && fixturesDirectory is not null)
        {
            VerifyParentRunRootStillOwned(parentRunRoot, fixturesDirectory);
            if (!string.Equals(parent, fixturesDirectory, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetDirectoryName(fixturesDirectory), parentRunRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("待释放槽位已不在父进程独立运行根的受控 fixtures 下。");
        }
        var marker = ReadMarker(Root);
        if (marker.FormatVersion != MarkerFormatVersion
            || !string.Equals(marker.Owner, expectedOwner, StringComparison.Ordinal)
            || !string.Equals(marker.Role, expectedRole, StringComparison.Ordinal)
            || !string.Equals(marker.Root, Root, StringComparison.OrdinalIgnoreCase)
            || marker.Nonce != OwnershipNonce || marker.OldDate != OldDate)
            throw new InvalidOperationException("工作区标记的 owner、root、nonce、角色或日期不再属于本次实例。");
        VerifyClaim(ClaimPath, Root, OwnershipNonce, claimToken);
    }

    public static IReadOnlyList<string> CaptureOwnedTree(string root)
    {
        var entries = new List<string>();
        Walk(root, string.Empty, entries);
        entries.Sort(StringComparer.Ordinal);
        return entries;
    }

    private static void Walk(string directory, string relative, List<string> entries)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 }))
        {
            var rel = string.IsNullOrEmpty(relative) ? Path.GetFileName(entry) : relative + "/" + Path.GetFileName(entry);
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                var target = (attrs & FileAttributes.Directory) != 0 ? new DirectoryInfo(entry).LinkTarget : new FileInfo(entry).LinkTarget;
                entries.Add(rel + "|reparse|" + attrs + "|" + target);
            }
            else if ((attrs & FileAttributes.Directory) != 0)
            {
                entries.Add(rel + "|directory");
                Walk(entry, rel, entries);
            }
            else
            {
                entries.Add(rel + "|file|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry))));
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Exchange(ref released, 1) != 0) return;
        if (!EntryPresent(Root)) return;
        try
        {
            // 释放任何子项之前先确认根/受控父级、真实标记和本次独占认领凭据仍是同一所有权。
            VerifyOwnershipForRelease();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            var refusal = new InvalidOperationException("释放前工作区所有权核验失败；已停止本对象清理并保留槽位现场，未删除任何子项。", exception);
            RecordOwnershipRefusal(refusal);
            throw refusal;
        }
        DetachAllDirectoryReparsePoints(Root);
        DeleteOrdinaryOwnedTree(Root);
        Directory.Delete(Root, recursive: false);
        if (Directory.Exists(Root)) throw new IOException("自有工作区未能完全清理：" + Root);
        var recreated = false;
        try { recreated = Directory.Exists(Root) || File.Exists(Root); } catch { }
        if (recreated) throw new IOException("自有工作区根出现残留：" + Root);
    }

    /// <summary>只在释放所有权核验失败时写运行根外证据：不读取/复制槽位内文件，仅白名单元数据与脱敏异常摘要。</summary>
    private void RecordOwnershipRefusal(InvalidOperationException failure)
    {
        try
        {
            var configured = Environment.GetEnvironmentVariable(OwnershipDiagnosticsEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured)) return;
            var evidenceDirectory = Path.GetFullPath(configured);
            var runRootEnvironment = Environment.GetEnvironmentVariable(IndependentRunRootEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(runRootEnvironment) && Path.IsPathFullyQualified(runRootEnvironment))
            {
                var containingRunRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runRootEnvironment));
                if (string.Equals(evidenceDirectory, containingRunRoot, StringComparison.OrdinalIgnoreCase)
                    || evidenceDirectory.StartsWith(containingRunRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
            }
            if (string.Equals(evidenceDirectory, Root, StringComparison.OrdinalIgnoreCase)
                || evidenceDirectory.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
            var runId = Environment.GetEnvironmentVariable(RunIdEnvironmentVariable) ?? string.Empty;
            var safeRunId = new string(runId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(64).ToArray());
            if (safeRunId.Length == 0) safeRunId = "norun";
            var parts = new List<string>();
            for (Exception? current = failure; current is not null && parts.Count < 8; current = current.InnerException)
                parts.Add(current.Message);
            var reason = string.Join(" | ", parts);
            foreach (var sensitivePath in new[] { Root, parentRunRoot, fixturesDirectory })
            {
                if (!string.IsNullOrWhiteSpace(sensitivePath))
                    reason = reason.Replace(sensitivePath, sensitivePath == Root ? "<owned-slot>" : "<run-root>", StringComparison.OrdinalIgnoreCase);
            }
            reason = reason.Replace('\r', ' ').Replace('\n', ' ');
            if (reason.Length > 1200) reason = reason[..1200] + "…";
            var record = new
            {
                schema = "exusi-owned-workspace-refusal-v1",
                runId,
                processId = Environment.ProcessId,
                recordedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                slotId = Path.GetFileName(Root),
                slotNonce = OwnershipNonce.ToString("D"),
                owner = expectedOwner,
                reasonCode = "release-ownership-verification-failed",
                reason,
            };
            var json = JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(evidenceDirectory);
            var destination = Path.Combine(evidenceDirectory, RefusalFilePrefix + safeRunId + "-" + Guid.NewGuid().ToString("N") + ".json");
            var bytes = Encoding.UTF8.GetBytes(json);
            using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception)
        {
            // 证据写失败不得替换或吞掉原始所有权拒绝异常，也不得触发对槽位的进一步操作。
        }
    }

    private static void DetachAllDirectoryReparsePoints(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 }))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry, recursive: false);
                    if (EntryPresent(entry)) throw new IOException("目录junction仍未摘除，拒绝递归清理：" + entry);
                }
                else
                {
                    File.Delete(entry);
                    if (EntryPresent(entry)) throw new IOException("文件符号链接仍未摘除，拒绝递归清理：" + entry);
                }
            }
            else if ((attrs & FileAttributes.Directory) != 0)
            {
                DetachAllDirectoryReparsePoints(entry);
            }
        }
    }

    private static void DeleteOrdinaryOwnedTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 }))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException("预期重解析点已全部摘除，仍未消失：" + entry);
            if ((attrs & FileAttributes.Directory) != 0)
            {
                DeleteOrdinaryOwnedTree(entry);
                Directory.Delete(entry, recursive: false);
            }
            else File.Delete(entry);
        }
    }

    public void Dispose() => Release();
}
