using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.Extension.Runtime.Tests;

/// <summary>
/// 用真实插件程序集跑一遍"发现 → 启动 → 禁用 → 重新启用"的链路，
/// 保证插件开关驱动的是运行时状态而不只是配置文件。
/// </summary>
public sealed class ExtensionRuntimeTests
{
    private const string Manifest = """
    {
      "schemaVersion": 1,
      "id": "test.plugin",
      "type": "plugin",
      "name": "Test plugin",
      "version": "1.0.0",
      "apiVersion": "1",
      "publisher": "ExusiAI",
      "minimumHostVersion": "0.1.0",
      "entryPoint": {
        "assembly": "ExusiAI.Extension.TestPlugin.dll",
        "type": "ExusiAI.Extension.TestPlugin.TestPlugin"
      }
    }
    """;

    [Fact]
    public async Task EnableDisableCycleDrivesRuntimeState()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);

            var entry = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Running, entry.State);

            await runtime.SetEnabledAsync("test.plugin", false);
            Assert.Equal(PackageState.Disabled, Assert.Single(runtime.Entries).State);

            await runtime.SetEnabledAsync("test.plugin", true);
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DisabledPackageIsSkippedDuringStartup()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync(["test.plugin"]);

            var entry = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Disabled, entry.State);
            Assert.Null(entry.Instance);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task UnknownPackageIsRejected()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);

            await Assert.ThrowsAsync<KeyNotFoundException>(() => runtime.SetEnabledAsync("missing.plugin", false));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static ExtensionRuntime CreateRuntime() => new(
        new PackageDiscoveryService(
            new ManifestParser(),
            new ManifestValidator(),
            NullLogger<PackageDiscoveryService>.Instance),
        NullLogger<ExtensionRuntime>.Instance);

    private static string CreatePackageRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "runtime-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(root, "test.plugin");
        Directory.CreateDirectory(package);
        File.Copy(
            typeof(ExusiAI.Extension.TestPlugin.TestPlugin).Assembly.Location,
            Path.Combine(package, "ExusiAI.Extension.TestPlugin.dll"));
        File.WriteAllText(Path.Combine(package, "package.json"), Manifest);
        return root;
    }

    private static void TryDelete(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
