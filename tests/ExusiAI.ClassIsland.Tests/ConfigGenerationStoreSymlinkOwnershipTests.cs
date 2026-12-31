using System.Security.Cryptography;
using System.Text;
using ClassIsland.Shared.Helpers;
using ExusiAI.TestSupport;

namespace ExusiAI.ClassIsland.Tests;

/// <summary>r81 阻断二：真实NTFS末级链接正反例只操作本轮自有随机工作区；不向破坏性API传外部路径，不依赖预置env。</summary>
[Collection("OwnedWorkspaceEnvironment")]
public sealed class ConfigGenerationStoreSymlinkOwnershipTests
{
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    [NtfsFact]
    public void RealOwnedNtfsFileSymlink_DeleteIfUnchanged_RejectsAndLeavesOwnedLinkAndVictimByteForByteUnchanged()
    {
        using var ws = OwnedTestWorkspace.Adopt("atomic-linked");
        var victim = ws.Resolve("atomic/victim.txt");
        var link = ws.Resolve("atomic/candidate.txt");
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "必须是父进程本轮预建的真实NTFS文件符号链接");
        var victimBytes = File.ReadAllBytes(victim);

        var failure = Record.Exception(() => AtomicFileWriter.DeleteIfUnchanged(link, Hash(victimBytes)));

        Assert.IsType<AtomicFileTargetChangedException>(failure);
        Assert.True(File.Exists(link));
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "拒绝删除后链接自身必须仍在");
        Assert.Equal(victimBytes, File.ReadAllBytes(victim));
    }

    [NtfsFact]
    public void OwnedRegularFile_DeleteIfUnchanged_StillDeletesOnlyThatOwnedOrdinaryTarget()
    {
        using var ws = OwnedTestWorkspace.Create("ci-atomic-regular");
        var bytes = Encoding.UTF8.GetBytes("本轮自有普通文件正例，仍应正常删除");
        var path = ws.WriteBytes("owned-regular.bin", bytes);
        var sibling = ws.WriteBytes("owned-sibling.bin", bytes);

        AtomicFileWriter.DeleteIfUnchanged(path, Hash(bytes));

        Assert.False(File.Exists(path));
        Assert.Equal(bytes, File.ReadAllBytes(sibling));
    }

    [NtfsFact]
    public void OwnedBrokenFileSymlink_IsRejectedWithoutRecreatingTargetOrRemovingLink()
    {
        using var ws = OwnedTestWorkspace.Adopt("atomic-linked");
        var victim = ws.Resolve("atomic/victim.txt");
        var link = ws.Resolve("atomic/candidate.txt");
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        var original = File.ReadAllBytes(victim);
        File.Delete(victim);

        var failure = Record.Exception(() => AtomicFileWriter.DeleteIfUnchanged(link, Hash(original)));

        Assert.IsAssignableFrom<IOException>(failure);
        Assert.True(failure is FileNotFoundException or AtomicFileTargetChangedException, "断链必须在删除前被拒绝，不能当成可删除普通文件");
        Assert.True(File.Exists(link));
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        Assert.False(File.Exists(victim), "失败路径不得在链接目标位置重建文件");
    }

    [NtfsFact]
    public void OwnedLinkReplacedByOrdinaryFileWithUnknownHash_RejectsAndLeavesReplacementAndOldVictimUnchanged()
    {
        using var ws = OwnedTestWorkspace.Adopt("atomic-linked");
        var link = ws.Resolve("atomic/candidate.txt");
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        var old = File.ReadAllBytes(ws.Resolve("atomic/victim.txt"));
        var replacement = Encoding.UTF8.GetBytes("随后替换链接的普通文件，不属于同一已核验代");
        File.Delete(link);
        File.WriteAllBytes(link, replacement);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) == 0, "应已替换为自有普通文件");

        var failure = Record.Exception(() => AtomicFileWriter.DeleteIfUnchanged(link, Hash(old)));

        Assert.IsType<AtomicFileTargetChangedException>(failure);
        Assert.Equal(replacement, File.ReadAllBytes(link));
        Assert.Equal(old, File.ReadAllBytes(ws.Resolve("atomic/victim.txt")));
    }

    [NtfsFact]
    public void OwnedTargetLockedForRead_DoesNotDeleteLinkAndBecomesReadableAfterRelease()
    {
        using var ws = OwnedTestWorkspace.Adopt("atomic-linked");
        var victim = ws.Resolve("atomic/victim.txt");
        var link = ws.Resolve("atomic/candidate.txt");
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        var bytes = File.ReadAllBytes(victim);
        using var hold = new FileStream(victim, FileMode.Open, FileAccess.Read, FileShare.None);

        var failure = Record.Exception(() => AtomicFileWriter.DeleteIfUnchanged(link, Hash(bytes)));

        Assert.IsAssignableFrom<IOException>(failure);
        Assert.True(File.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        hold.Dispose();
        Assert.Equal(bytes, File.ReadAllBytes(victim));
    }
}
