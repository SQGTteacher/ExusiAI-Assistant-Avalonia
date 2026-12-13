using ExusiAI.Extension.Runtime;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class PackagePlatformInspectorTests
{
    [Fact]
    public void DetectsAvaloniaContractFromPluginAssembly()
    {
        var path = typeof(ExusiAI.Extension.TestPlugin.TestPlugin).Assembly.Location;

        Assert.Equal(PackagePlatform.Avalonia, PackagePlatformInspector.Detect(path));
    }

    [Fact]
    public void TreatsLayerAgnosticAssemblyAsAgnostic()
    {
        var path = typeof(PackagePlatformInspector).Assembly.Location;

        Assert.Equal(PackagePlatform.Agnostic, PackagePlatformInspector.Detect(path));
    }

    [Fact]
    public void ReturnsUnknownForNonAssemblyFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", $"fake-{Guid.NewGuid():N}.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a portable executable");
        try
        {
            Assert.Equal(PackagePlatform.Unknown, PackagePlatformInspector.Detect(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReturnsUnknownForMissingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", $"missing-{Guid.NewGuid():N}.dll");

        Assert.Equal(PackagePlatform.Unknown, PackagePlatformInspector.Detect(path));
    }
}
