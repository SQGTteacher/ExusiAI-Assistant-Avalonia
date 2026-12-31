using System.Text;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>P1-2：真实 ExtensionRuntime 加载真实测试插件，与宿主预算函数串联；不使用替身运行时。</summary>
[Collection("HostProcessEnvironment")]
public sealed class RuntimePreparationHostIntegrationTests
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
    public async Task HostBudgetTimeout_RealRuntimeLatePluginSuccess_DoesNotCreateUsableLeaseOrDoubleCancelAndNewRoundIsIsolated()
    {
        var root = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "runtime-host-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(root, "test.plugin");
        Directory.CreateDirectory(package);
        File.Copy(typeof(ExusiAI.Extension.TestPlugin.TestPlugin).Assembly.Location, Path.Combine(package, "ExusiAI.Extension.TestPlugin.dll"));
        File.WriteAllText(Path.Combine(package, "package.json"), Manifest);
        try
        {
            var logs = new List<string>();
            await using var runtime = new ExtensionRuntime(
                new PackageDiscoveryService(new ManifestParser(), new ManifestValidator(), new CapturingLogger<PackageDiscoveryService>(logs)),
                new CapturingLogger<ExtensionRuntime>(logs));
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            var type = RequireRunningTestPlugin(runtime, root, logs);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            type.GetField("PrepareGate")!.SetValue(null, gate.Task);
            type.GetField("PreparedOutcome")!.SetValue(null, ExtensionStopPreparationResult.Persisted);

            var timedOut = await App.AwaitRuntimePreparationForStopAsync(
                token => runtime.PrepareForStopAsync(ExtensionStopReason.Exit, token),
                TimeSpan.FromMilliseconds(80), "real runtime preparation budget expired");

            Assert.Equal(ExtensionStopPreparationStatus.TimedOut, timedOut.Status);
            Assert.Null(timedOut.Lease);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (StaticInt(type, "CancelCalls") == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.Equal(1, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);

            // 旧准备实际迟到成功：运行时已把原参与者从可交接轮次排除，不能因此产生可被调用方使用的 Late Lease 或再次解冻调用。
            gate.SetResult();
            var settled = DateTime.UtcNow + TimeSpan.FromMilliseconds(250);
            while (DateTime.UtcNow < settled) await Task.Delay(10);
            Assert.Equal(1, StaticInt(type, "CancelCalls"));

            // 新轮次独立成功，并持有只撤销自己的真实一次性 Lease；旧轮迟到完成不能消耗或撤销它。
            type.GetField("PrepareGate")!.SetValue(null, null);
            var next = await App.AwaitRuntimePreparationForStopAsync(
                token => runtime.PrepareForStopAsync(ExtensionStopReason.Exit, token),
                TimeSpan.FromSeconds(5), "unused new round budget");
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, next.Status);
            Assert.NotNull(next.Lease);
            Assert.Equal(2, StaticInt(type, "PrepareCalls"));
            Assert.Equal(1, StaticInt(type, "CancelCalls"));
            await next.Lease!.CancelAsync();
            await next.Lease.CancelAsync();
            Assert.Equal(2, StaticInt(type, "CancelCalls"));
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
            Assert.Equal(0, StaticInt(type, "StopCalls"));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("timeout")]
    [InlineData("fault")]
    public async Task RealRuntimePreparationEarlyFailure_IsNotMisreportedAsHostBudgetTimeout(string kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "runtime-host-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(root, "test.plugin");
        Directory.CreateDirectory(package);
        File.Copy(typeof(ExusiAI.Extension.TestPlugin.TestPlugin).Assembly.Location, Path.Combine(package, "ExusiAI.Extension.TestPlugin.dll"));
        File.WriteAllText(Path.Combine(package, "package.json"), Manifest);
        try
        {
            var logs = new List<string>();
            await using var runtime = new ExtensionRuntime(
                new PackageDiscoveryService(new ManifestParser(), new ManifestValidator(), new CapturingLogger<PackageDiscoveryService>(logs)),
                new CapturingLogger<ExtensionRuntime>(logs));
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);
            // 不用空值抑制符掩盖启动状态：先核对唯一包、Running、实例和可用失败原因，再取夹具类型。
            var type = RequireRunningTestPlugin(runtime, root, logs);
            if (kind == "canceled")
            {
                type.GetField("PrepareGate")!.SetValue(null, Task.FromCanceled(new CancellationToken(true)));
            }
            else if (kind == "timeout")
            {
                type.GetField("ThrowTimeoutOnPrepare")!.SetValue(null, true);
            }
            else
            {
                type.GetField("PrepareGate")!.SetValue(null, Task.FromException(new InvalidOperationException("fixture real plugin prepare fault")));
            }

            var result = await App.AwaitRuntimePreparationForStopAsync(
                token => runtime.PrepareForStopAsync(ExtensionStopReason.Exit, token),
                TimeSpan.FromSeconds(5), "host budget did not expire");

            Assert.False(result.IsDurable);
            Assert.NotEqual(ExtensionStopPreparationStatus.TimedOut, result.Status);
            Assert.Null(result.Lease);
            Assert.Equal(PackageState.Running, Assert.Single(runtime.Entries).State);
            // 夹具故障已证明；清掉注入，让 await using 的正常清理能调用真实 StopAsync。
            type.GetField("PrepareGate")!.SetValue(null, null);
            type.GetField("ThrowTimeoutOnPrepare")!.SetValue(null, false);
            type.GetField("PrepareFailureMessage")!.SetValue(null, null);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task RealRuntimePreparation_ControlledStartFailure_ReportsFailedStageWithCapturedEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "ExusiAI.Tests", "runtime-host-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(root, "test.plugin");
        Directory.CreateDirectory(package);
        File.Copy(typeof(ExusiAI.Extension.TestPlugin.TestPlugin).Assembly.Location, Path.Combine(package, "ExusiAI.Extension.TestPlugin.dll"));
        File.WriteAllText(Path.Combine(package, "package.json"), Manifest);
        var previous = Environment.GetEnvironmentVariable(ExusiAI.Extension.TestPlugin.TestPlugin.StartFailureEnvironmentVariable);
        Environment.SetEnvironmentVariable(ExusiAI.Extension.TestPlugin.TestPlugin.StartFailureEnvironmentVariable, "controlled r82 startup failure before stop preparation");
        try
        {
            var logs = new List<string>();
            await using var runtime = new ExtensionRuntime(
                new PackageDiscoveryService(new ManifestParser(), new ManifestValidator(), new CapturingLogger<PackageDiscoveryService>(logs)),
                new CapturingLogger<ExtensionRuntime>(logs));
            await runtime.DiscoverAsync(root);
            await runtime.StartAsync([]);

            var failure = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => Task.FromResult(RequireRunningTestPlugin(runtime, root, logs)));

            Assert.Contains("State=Failed", failure.Message);
            Assert.Contains("Instance=null", failure.Message);
            Assert.Contains("FailureCode=plugin-start-failed", failure.Message);
            Assert.Contains("controlled r82 startup failure before stop preparation", failure.Message);
            Assert.Contains(logs, line => line.Contains("failed during startup", StringComparison.Ordinal) && line.Contains("InvalidOperationException", StringComparison.Ordinal));
            var entry = Assert.Single(runtime.Entries);
            Assert.Equal(PackageState.Failed, entry.State);
            Assert.Null(entry.Instance);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExusiAI.Extension.TestPlugin.TestPlugin.StartFailureEnvironmentVariable, previous);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>真实启动必须可证实：失败时直接报告唯一包、状态、实例与原因，绝不在 Instance 上再触发空引用。</summary>
    private static Type RequireRunningTestPlugin(ExtensionRuntime runtime, string ownedRoot, IReadOnlyList<string> logs)
    {
        var entries = runtime.Entries;
        if (entries.Count != 1)
            Assert.Fail(StartupEvidence(runtime, ownedRoot, logs));
        var entry = entries[0];
        Assert.True(entry.State == PackageState.Running && entry.Instance is not null,
            StartupEvidence(runtime, ownedRoot, logs));
        return entry.Instance!.GetType();
    }

    private static string StartupEvidence(ExtensionRuntime runtime, string ownedRoot, IReadOnlyList<string> logs)
    {
        static string Clean(string? text, string root)
        {
            if (string.IsNullOrEmpty(text)) return "<null>";
            var sanitized = text.Replace(root, "<owned-test-root>", StringComparison.OrdinalIgnoreCase)
                .Replace(root.Replace('\\', '/'), "<owned-test-root>", StringComparison.OrdinalIgnoreCase);
            sanitized = sanitized.Replace('\r', ' ').Replace('\n', ' ');
            return sanitized.Length <= 600 ? sanitized : sanitized[..600] + "…";
        }
        var evidence = new StringBuilder();
        evidence.Append("真实测试插件启动状态核验失败：EntryCount=").Append(runtime.Entries.Count)
            .Append("；DiscoveryFailures=").Append(runtime.DiscoveryFailures.Length).AppendLine();
        foreach (var entry in runtime.Entries)
            evidence.Append("PackageId=").Append(entry.Package.Manifest.Id).Append("; State=").Append(entry.State)
                .Append("; Instance=").Append(entry.Instance is null ? "null" : entry.Instance.GetType().Name)
                .Append("; FailureCode=").Append(entry.FailureCode ?? "<null>")
                .Append("; FailureMessage=").Append(Clean(entry.FailureMessage, ownedRoot)).AppendLine();
        foreach (var failure in runtime.DiscoveryFailures)
            evidence.Append("DiscoveryFailureCode=").Append(failure.Code).Append("; Reason=").Append(Clean(failure.Message, ownedRoot)).AppendLine();
        evidence.Append("CapturedLogs=").Append(logs.Count).AppendLine();
        foreach (var line in logs.Take(24)) evidence.Append("LOG ").Append(Clean(line, ownedRoot)).AppendLine();
        return evidence.ToString();
    }

    private static int StaticInt(Type type, string field) => (int)type.GetField(field)!.GetValue(null)!;

    private sealed class CapturingLogger<T>(List<string> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = logLevel + ": " + formatter(state, exception)
                + (exception is null ? string.Empty : " | exception=" + exception.GetType().FullName + ": " + exception.Message);
            lock (logs) logs.Add(line);
        }
    }
}
