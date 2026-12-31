using System.Security.Cryptography;
using System.Text;
using ExusiAI.Infrastructure;

namespace ExusiAI.Core.Tests;

public sealed class StartupIsolationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingDataRootKeepsTheOriginalMutexName(string? root)
    {
        Assert.Equal(DataRootIsolation.DefaultSingleInstanceMutexName,
            DataRootIsolation.GetSingleInstanceMutexName(root));
    }

    [Fact]
    public void ArgumentsAreUnchangedWhenDataRootIsNotExplicitlyProvided()
    {
        string[] args = ["-m", "--verbose", "--uri", "classisland://app/home"];

        var ok = DataRootIsolation.TryParseArguments(args, out var forwarded, out var root, out var error);

        Assert.True(ok, error);
        Assert.Null(root);
        Assert.Equal(args, forwarded);
    }

    [Theory]
    [InlineData("--data-root")]
    [InlineData("--data-root", "-m")]
    [InlineData("--data-root", "   ")]
    public void MissingDataRootValueIsRejectedWithUsage(params string[] args)
    {
        var ok = DataRootIsolation.TryParseArguments(args, out _, out var root, out var error);

        Assert.False(ok);
        Assert.Null(root);
        Assert.Contains("--data-root", error!);
        Assert.Contains("--data-root", DataRootIsolation.Usage);
    }

    [Fact]
    public void InvalidDataRootValueIsRejected()
    {
        var ok = DataRootIsolation.TryParseArguments(["--data-root", "bad\0path"], out _, out var root, out var error);

        Assert.False(ok);
        Assert.Null(root);
        Assert.NotNull(error);
    }

    [Fact]
    public void DataRootArgumentIsRemovedFromForwardedArguments()
    {
        var rawRoot = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests", "a", "..", "root");
        var ok = DataRootIsolation.TryParseArguments(
            ["-m", "--data-root", rawRoot, "-r"], out var forwarded, out var root, out var error);

        Assert.True(ok, error);
        Assert.Equal(["-m", "-r"], forwarded);
        Assert.Equal(DataRootIsolation.GetSingleInstanceMutexName(root!),
            DataRootIsolation.GetSingleInstanceMutexName(rawRoot));
        Assert.True(DataRootIsolation.TryNormalizeDataRoot(rawRoot, out var normalized, out _));
        Assert.Equal(normalized, root);
    }

    [Fact]
    public void DataRootMayOnlyBeSpecifiedOnce()
    {
        var first = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests", "one");
        var second = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests", "two");

        Assert.False(DataRootIsolation.TryParseArguments(
            ["--data-root", first, "--data-root", second], out _, out _, out var error));
        Assert.Contains("只能", error!);
    }

    [Fact]
    public void DataRootEqualsFormIsRejected()
    {
        Assert.False(DataRootIsolation.TryParseArguments(
            ["--data-root=C:\\data"], out _, out _, out var error));
        Assert.Contains("--data-root", error!);
    }

    [Fact]
    public void NormalizedDataRootProducesStableMutexName()
    {
        var root = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests", "nested", "root");
        Assert.True(DataRootIsolation.TryNormalizeDataRoot(root, out var normalized, out var error), error);

        var fromNormalized = DataRootIsolation.GetSingleInstanceMutexName(normalized);
        var fromTrailingSeparator = DataRootIsolation.GetSingleInstanceMutexName(
            normalized + Path.DirectorySeparatorChar + ".");

        Assert.NotEqual(DataRootIsolation.DefaultSingleInstanceMutexName, fromNormalized);
        Assert.StartsWith(DataRootIsolation.DefaultSingleInstanceMutexName + ".", fromNormalized);
        Assert.Equal(fromNormalized, fromTrailingSeparator);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(fromNormalized, DataRootIsolation.GetSingleInstanceMutexName(normalized.ToLowerInvariant()));
        }

        var key = OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        var expected = $"{DataRootIsolation.DefaultSingleInstanceMutexName}.{Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
        Assert.Equal(expected, fromNormalized);
    }

    [Fact]
    public void ExplicitDefaultRootUsesTheLegacyDefaultMutexAndKeepsRealPathCasing()
    {
        var root = DataRootIsolation.GetDefaultDataRoot() + Path.DirectorySeparatorChar + ".";
        Assert.Equal(DataRootIsolation.DefaultSingleInstanceMutexName,
            DataRootIsolation.GetSingleInstanceMutexName(root));
        var isolated = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests", "CaseSensitive-" + Guid.NewGuid().ToString("N"));
        Assert.True(DataRootIsolation.TryNormalizeDataRoot(isolated + Path.DirectorySeparatorChar, out var actual, out var error), error);
        Assert.Equal(isolated, actual);
        Assert.False(actual.Contains("CASE-SENSITIVE", StringComparison.Ordinal));
        Assert.Equal(DataRootIsolation.GetSingleInstanceMutexName(isolated),
            DataRootIsolation.GetSingleInstanceMutexName(isolated.ToLowerInvariant()));
    }

    [Fact]
    public void DifferentDataRootsProduceDifferentMutexNames()
    {
        var parent = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests");
        var first = DataRootIsolation.GetSingleInstanceMutexName(Path.Combine(parent, "one"));
        var second = DataRootIsolation.GetSingleInstanceMutexName(Path.Combine(parent, "two"));

        Assert.NotEqual(first, second);
    }
}

public sealed class RestartCommandLineTests
{
    [Fact]
    public void OrdinaryRestartKeepsItsOriginalArgumentsExactly()
    {
        Assert.Equal(["-m", "-q"], RestartCommandLine.BuildSuccessorArguments(["-m", "-q"], null));
    }

    [Fact]
    public void RestartWithoutWaitMutexGetsExactlyOneWaitArgument()
    {
        Assert.Equal(["foo", "bar", "-m"], RestartCommandLine.BuildSuccessorArguments(["foo", "bar"], null));
        Assert.Equal(["--waitMutex", "foo"], RestartCommandLine.BuildSuccessorArguments(["--waitMutex", "foo"], null));
    }

    [Fact]
    public void RecoveryRestartGetsOneRecoveryArgumentAndNoDuplicateWait()
    {
        Assert.Equal(["-m", "-r"], RestartCommandLine.BuildSuccessorArguments(["-m", "-r"], null));
        Assert.Equal(["-r", "--waitMutex"],
            RestartCommandLine.BuildSuccessorArguments(["-r", "--recovery", "--waitMutex", "--recovery"], null));
    }

    [Fact]
    public void NormalRestartDoesNotCarryThePreviousRecoveryArgument()
    {
        Assert.Equal(["-m"], RestartCommandLine.BuildSuccessorArguments(["-m"], null));
    }

    [Fact]
    public void CurrentDataRootIsAppendedExactlyOnce()
    {
        var rawRoot = Path.Combine(Path.GetTempPath(), "exusiai-startup-tests", "restart-root");
        Assert.True(DataRootIsolation.TryNormalizeDataRoot(rawRoot, out var normalized, out var error), error);

        var args = RestartCommandLine.BuildSuccessorArguments(
            ["-m", "-r", "--recovery", "--data-root", "old", "--data-root=other", "-q"], rawRoot);

        Assert.Equal(["-m", "-r", "-q", "--data-root", normalized], args);
        Assert.Equal(1, args.Count(arg => arg == DataRootIsolation.Option));
    }
}
