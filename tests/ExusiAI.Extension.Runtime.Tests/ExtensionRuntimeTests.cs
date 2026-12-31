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
    public async Task DiscoverWithFilter_ExcludesRecoveryIsolatedPackageBeforeRuntimeCreatesOrStartsSlots()
    {
        var root = CreatePackageRoot();
        try
        {
            var blockedDirectory = Path.Combine(root, "blocked.plugin");
            Directory.CreateDirectory(blockedDirectory);
            File.Copy(
                typeof(ExusiAI.Extension.TestPlugin.TestPlugin).Assembly.Location,
                Path.Combine(blockedDirectory, "ExusiAI.Extension.TestPlugin.dll"));
            File.WriteAllText(Path.Combine(blockedDirectory, "package.json"),
                Manifest.Replace("\"id\": \"test.plugin\"", "\"id\": \"blocked.plugin\"", StringComparison.Ordinal));

            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync([root],
                package => !string.Equals(package.Manifest.Id, "blocked.plugin", StringComparison.OrdinalIgnoreCase));

            Assert.Equal("test.plugin", Assert.Single(runtime.Entries).Package.Manifest.Id);
            Assert.Empty(runtime.DiscoveryFailures);
            await runtime.StartAsync([]);
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => runtime.SetEnabledAsync("blocked.plugin", true));
        }
        finally { TryDelete(root); }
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

    [Fact]
    public async Task PreparedRoundLease_IsOneShot_BoundToGeneration_CannotCancelLaterRound()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            // 运行时从包目录加载自己的插件实例/程序集；用该实例的静态计数观察真实回调，不能读测试引用副本。
            var instance = Assert.Single(runtime.Entries).Instance;
            Assert.NotNull(instance);
            var cancelField = instance!.GetType().GetField("CancelCalls")!;
            var prepareField = instance.GetType().GetField("PrepareCalls")!;
            cancelField.SetValue(null, 0);
            prepareField.SetValue(null, 0);
            var first = await runtime.PrepareForStopAsync(ExtensionStopReason.Exit);
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, first.Status);
            Assert.NotNull(first.Lease);
            var second = await runtime.PrepareForStopAsync(ExtensionStopReason.Exit);
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, second.Status);
            Assert.NotNull(second.Lease);
            Assert.NotSame(first.Lease, second.Lease);

            // A 已成功但调用方稍后迟到取消：此时 B 才是最新一轮，旧句柄只能无操作。
            await first.Lease!.CancelAsync();
            await first.Lease.CancelAsync();
            Assert.Equal(0, (int)cancelField.GetValue(null)!);
            // B 自己的一次性句柄取消一次成功，重复取消幂等不再触碰插件。
            await second.Lease!.CancelAsync();
            await second.Lease.CancelAsync();
            Assert.Equal(1, (int)cancelField.GetValue(null)!);
            Assert.Equal(2, (int)prepareField.GetValue(null)!);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task StopAsync_RealLoadedPlugin_PersistsStopsAndUnloadsBeforeReturning()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var instance = Assert.Single(runtime.Entries).Instance!;
            var type = instance.GetType();

            await runtime.StopAsync();

            var stopped = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Stopped, stopped.State);
            Assert.Null(stopped.Instance);
            Assert.Equal(1, (int)type.GetField("PrepareCalls")!.GetValue(null)!);
            Assert.Equal(1, StaticInt(type, "StopCalls"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task StopAsync_RealLoadedPluginStopThrows_CleansUpAndRecordsRetryableFailureWithoutFaultingCaller()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var type = Assert.Single(runtime.Entries).Instance!.GetType();
            type.GetField("ThrowOnStop")!.SetValue(null, true);

            await runtime.StopAsync();

            var failed = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Failed, failed.State);
            Assert.Null(failed.Instance);
            Assert.Equal("plugin-stop-failed", failed.FailureCode);
            // 第一次是正常停机路径，第二次是失败后的尽力清理；两次异常都必须留在运行时边界内。
            Assert.Equal(2, StaticInt(type, "StopCalls"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task StopAsync_CanceledWhileRealPluginStopping_RestoresRunningAndCanRetryToStopped()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var instance = Assert.Single(runtime.Entries).Instance!;
            var type = instance.GetType();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            type.GetField("StopGate")!.SetValue(null, gate.Task);
            using var cancellation = new CancellationTokenSource();

            var stopping = runtime.StopAsync(cancellation.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (StaticInt(type, "StopCalls") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the real plugin did not enter StopAsync within five seconds");
                await Task.Delay(10);
            }
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping);

            var canceled = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Running, canceled.State);
            Assert.Same(instance, canceled.Instance);
            Assert.Equal(1, StaticInt(type, "StopCalls"));
            Assert.Equal(1, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));

            // 放行底层等待后重试必须仍能保存、停止并清理同一实例；取消不能把运行时留在不可恢复状态。
            gate.SetResult();
            await runtime.StopAsync();
            var stopped = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Stopped, stopped.State);
            Assert.Null(stopped.Instance);
            Assert.Equal(2, StaticInt(type, "StopCalls"));
            Assert.Equal(2, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task DisableCanceledWhileRealPluginStopping_CancelsSuccessfulPreparationForSurvivingRunningInstance()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var instance = Assert.Single(runtime.Entries).Instance!;
            var type = instance.GetType();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            type.GetField("StopGate")!.SetValue(null, gate.Task);
            using var cancellation = new CancellationTokenSource();

            var disabling = runtime.SetEnabledAsync("test.plugin", false, cancellation.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (StaticInt(type, "StopCalls") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the real plugin did not enter StopAsync within five seconds");
                await Task.Delay(10);
            }
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disabling);

            var survived = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Running, survived.State);
            Assert.Same(instance, survived.Instance);
            Assert.Equal(1, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "StopCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));

            gate.SetResult();
            await runtime.SetEnabledAsync("test.plugin", false);
            var disabled = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Disabled, disabled.State);
            Assert.Null(disabled.Instance);
            Assert.Equal(2, StaticInt(type, "PrepareCalls"));
            Assert.Equal(2, StaticInt(type, "StopCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RemoveCanceledWhileRealPluginStopping_CancelsSuccessfulPreparationForSurvivingRunningInstance()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var instance = Assert.Single(runtime.Entries).Instance!;
            var type = instance.GetType();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            type.GetField("StopGate")!.SetValue(null, gate.Task);
            using var cancellation = new CancellationTokenSource();

            var removing = runtime.RemoveAsync("test.plugin", cancellation.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (StaticInt(type, "StopCalls") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the real plugin did not enter StopAsync within five seconds");
                await Task.Delay(10);
            }
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removing);

            var survived = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Running, survived.State);
            Assert.Same(instance, survived.Instance);
            Assert.Equal(1, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "StopCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));

            gate.SetResult();
            var package = await runtime.RemoveAsync("test.plugin");
            Assert.Equal("test.plugin", package.Manifest.Id);
            Assert.Empty(runtime.Entries);
            Assert.Equal(2, StaticInt(type, "PrepareCalls"));
            Assert.Equal(2, StaticInt(type, "StopCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task LateCancelFromRemovedInstance_AfterRealReload_DoesNotReachReplacementOrNewRound()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var oldInstance = Assert.Single(runtime.Entries).Instance;
            Assert.NotNull(oldInstance);
            var oldRound = await runtime.PrepareForStopAsync(ExtensionStopReason.Exit);
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, oldRound.Status);
            Assert.NotNull(oldRound.Lease);
            Assert.Equal(1, StaticInt(oldInstance!.GetType(), "PrepareCalls"));

            // 真实卸载旧实例并释放加载上下文，再让运行时重新加载同路径程序集，得到独立的新实例。
            var package = await runtime.RemoveAsync("test.plugin");
            Assert.Empty(runtime.Entries);
            await runtime.AddAndStartAsync(package);
            var replacement = Assert.Single(runtime.Entries).Instance;
            Assert.NotNull(replacement);
            Assert.NotSame(oldInstance, replacement);
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
            var type = replacement!.GetType();
            Assert.Equal(0, StaticInt(type, "PrepareCalls"));
            Assert.Equal(0, StaticInt(type, "CancelCalls"));
            Assert.Equal(0, StaticInt(type, "StopCalls"));

            // 旧实例已离开运行时后，旧代次租约迟到及重复取消都不能取消或停止替换实例。
            await oldRound.Lease!.CancelAsync();
            await oldRound.Lease.CancelAsync();
            Assert.Equal(0, StaticInt(oldInstance.GetType(), "CancelCalls"));
            Assert.Equal(0, StaticInt(type, "CancelCalls"));
            Assert.Equal(0, StaticInt(type, "StopCalls"));
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
            Assert.Same(replacement, Assert.Single(runtime.Entries).Instance);

            // 新实例仍能独立准备并由自己的租约撤销一次；旧租约没有消耗或改写新轮次。
            var newRound = await runtime.PrepareForStopAsync(ExtensionStopReason.Exit);
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, newRound.Status);
            Assert.NotNull(newRound.Lease);
            Assert.NotSame(oldRound.Lease, newRound.Lease);
            await newRound.Lease!.CancelAsync();
            await newRound.Lease.CancelAsync();
            Assert.Equal(1, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));
            Assert.Equal(0, StaticInt(type, "StopCalls"));
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task TimedOutPreparation_PluginLateTokenUseSurvivesHostBudgetDisposalUntilRealTaskCompletes()
    {
        var root = CreatePackageRoot();
        try
        {
            await using var runtime = CreateRuntime();
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var instance = Assert.Single(runtime.Entries).Instance;
            Assert.NotNull(instance);
            var type = instance!.GetType();
            type.GetField("PrepareDelay")!.SetValue(null, TimeSpan.FromMilliseconds(280));
            type.GetField("LateTokenUseSucceeded")!.SetValue(null, 0);
            type.GetField("LateTokenUseFailed")!.SetValue(null, 0);
            type.GetField("LateTokenFailure")!.SetValue(null, null);

            var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(35));
            var prepared = await runtime.PrepareForStopAsync(ExtensionStopReason.Exit, budget.Token);
            budget.Dispose(); // 宿主预算返回即释放自己的CTS；插件Task仍真实运行，运行时不能把宿主令牌直接交给它。

            Assert.Equal(ExtensionStopPreparationStatus.TimedOut, prepared.Status);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (StaticInt(type, "LateTokenUseSucceeded") + StaticInt(type, "LateTokenUseFailed") == 0
                && watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }

            Assert.True(StaticInt(type, "LateTokenUseSucceeded") == 1, Convert.ToString(type.GetField("LateTokenFailure")!.GetValue(null)));
            Assert.Equal(0, StaticInt(type, "LateTokenUseFailed"));
            Assert.Null(type.GetField("LateTokenFailure")!.GetValue(null));
        }
        finally { TryDelete(root); }
    }

    private static int StaticInt(Type type, string field) => (int)type.GetField(field)!.GetValue(null)!;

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
