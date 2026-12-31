using System;
using System.IO;
using ExusiAI.Extension.Runtime;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>把启动恢复报告翻译成只读隔离判定；外壳展示与运行时真实发现共用同一规则。</summary>
internal static class PluginStartupIsolation
{
    internal static bool BlocksAll(PackageRecoveryReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.HasErrors
            && report.UnresolvedPackageIds.Count == 0 && report.UnresolvedRoots.Count == 0;
    }

    internal static bool IsBlocked(DiscoveredPackage package, PackageRecoveryReport report, bool blockAll)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(report);
        return blockAll
            || report.UnresolvedPackageIds.Contains(package.Manifest.Id)
            || report.UnresolvedRoots.Contains(NormalizeRoot(package.RootPath));
    }

    private static string NormalizeRoot(string root) =>
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
