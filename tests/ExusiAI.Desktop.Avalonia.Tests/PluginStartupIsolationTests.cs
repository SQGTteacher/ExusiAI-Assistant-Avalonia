using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;

namespace ExusiAI.Desktop.Avalonia.Tests;

[Collection("HostProcessEnvironment")]
public sealed class PluginStartupIsolationTests
{
    [Fact]
    public void UnresolvedIdentityOrRoot_BlocksMatchingPackagesOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "startup-isolation-" + Guid.NewGuid().ToString("N"));
        var blockedRoot = Path.Combine(root, "blocked-root");
        var report = new PackageRecoveryReport();
        report.Errors.Add("unresolved recovery transaction");
        report.UnresolvedPackageIds.Add("blocked.by.id");
        report.UnresolvedRoots.Add(Path.GetFullPath(blockedRoot));

        Assert.False(PluginStartupIsolation.BlocksAll(report));
        Assert.True(PluginStartupIsolation.IsBlocked(Package("blocked.by.id", Path.Combine(root, "a")), report, false));
        Assert.True(PluginStartupIsolation.IsBlocked(Package("other", blockedRoot + Path.DirectorySeparatorChar), report, false));
        Assert.False(PluginStartupIsolation.IsBlocked(Package("healthy", Path.Combine(root, "healthy")), report, false));
    }

    [Fact]
    public void UnresolvedErrorWithoutSpecificPackage_BlocksEveryRuntimeCandidate()
    {
        var report = new PackageRecoveryReport();
        report.Errors.Add("unresolved recovery transaction without identity");
        var blockAll = PluginStartupIsolation.BlocksAll(report);

        Assert.True(blockAll);
        Assert.True(PluginStartupIsolation.IsBlocked(
            Package("healthy", Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "startup-healthy")), report, blockAll));
    }

    [Fact]
    public void ResolvedReport_LeavesAllCandidatesAvailable()
    {
        var report = new PackageRecoveryReport();
        report.Recovered.Add("recovered transaction");
        var blockAll = PluginStartupIsolation.BlocksAll(report);

        Assert.False(blockAll);
        Assert.False(PluginStartupIsolation.IsBlocked(
            Package("healthy", Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "startup-healthy")), report, blockAll));
    }

    private static DiscoveredPackage Package(string id, string root) => new(
        root, Path.Combine(root, "package.json"),
        new PackageManifest
        {
            SchemaVersion = 1,
            Id = id,
            Type = PackageType.Plugin,
            DisplayName = id,
            Version = "1.0.0",
            ApiVersion = "1",
            Publisher = "tests",
            MinimumHostVersion = "0.1.0"
        });
}
