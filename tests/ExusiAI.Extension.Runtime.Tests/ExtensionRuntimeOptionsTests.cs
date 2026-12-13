using ExusiAI.Extension.Runtime;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class ExtensionRuntimeOptionsTests
{
    [Fact]
    public void DefaultSharesContractsAndUiStack()
    {
        var shared = ExtensionRuntimeOptions.DefaultSharedAssemblies;

        Assert.Contains("ExusiAI.Extension.Abstractions", shared);
        Assert.Contains("ExusiAI.Extension.Avalonia", shared);
        Assert.Contains("Avalonia", shared);
        Assert.Contains("ClassIsland", shared);
    }

    [Fact]
    public void ArchivedWpfContractIsNoLongerShared()
    {
        // WPF 契约已归档到 legacy/，Avalonia 宿主不应再把它当共享程序集暴露给插件。
        Assert.DoesNotContain("ExusiAI.Extension.Wpf", ExtensionRuntimeOptions.DefaultSharedAssemblies);
    }

    [Fact]
    public void DefaultOptionsReuseSharedListAndAllowAvaloniaExtensions()
    {
        var options = ExtensionRuntimeOptions.Default;

        Assert.True(options.AllowAvaloniaExtensions);
        Assert.Same(ExtensionRuntimeOptions.DefaultSharedAssemblies, options.SharedAssemblies);
    }

    [Fact]
    public void CustomOptionsCanNarrowSharedAssemblies()
    {
        var options = new ExtensionRuntimeOptions { SharedAssemblies = ["ExusiAI.Extension.Abstractions"] };

        Assert.Single(options.SharedAssemblies);
        Assert.True(options.AllowAvaloniaExtensions);
    }
}
