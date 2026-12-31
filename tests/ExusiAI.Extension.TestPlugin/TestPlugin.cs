using Avalonia.Controls;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;

namespace ExusiAI.Extension.TestPlugin;

/// <summary>测试用插件：向 Avalonia 宿主贡献一个页面，验证插件加载与页面挂载链路。</summary>
public sealed class TestPlugin : ExtensionPluginBase, IAvaloniaExtension, IExtensionStopPreparation
{
    public static int PrepareCalls;
    public static int CancelCalls;
    public static int StopCalls;
    public static Task StopGate = Task.CompletedTask;
    public static bool ThrowOnStop;
    // 仅r70延迟准备夹具：默认零延迟，不改变既有运行时用例；动态加载副本通过这些静态字段观察真实迟到令牌使用。
    public static TimeSpan PrepareDelay = TimeSpan.Zero;
    // 仅P1-2屏障夹具：默认null/零延迟不改变既有插件；测试可通过动态加载副本等待真实迟到成功或注入主动失败。
    public static Task? PrepareGate;
    public static ExtensionStopPreparationResult? PreparedOutcome;
    public static string? PrepareFailureMessage;
    public static bool ThrowTimeoutOnPrepare;
    public static int LateTokenUseSucceeded;
    public static int LateTokenUseFailed;
    public static string? LateTokenFailure;

    public async Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref PrepareCalls);
        if (PrepareGate is { } gate) await gate.ConfigureAwait(false);
        if (ThrowTimeoutOnPrepare) throw new TimeoutException("plugin itself timed out before host budget");
        if (PrepareFailureMessage is { } failure) throw new InvalidOperationException(failure);
        if (PrepareDelay > TimeSpan.Zero)
        {
            await Task.Delay(PrepareDelay).ConfigureAwait(false);
            try
            {
                using var registration = cancellationToken.Register(static () => { });
                if (!cancellationToken.WaitHandle.WaitOne(0))
                    throw new InvalidOperationException("late readable canceled token WaitHandle was not signaled");
                Interlocked.Increment(ref LateTokenUseSucceeded);
            }
            catch (Exception exception)
            {
                LateTokenFailure = exception.GetType().FullName + ": " + exception.Message;
                Interlocked.Increment(ref LateTokenUseFailed);
            }
        }
        return PreparedOutcome ?? ExtensionStopPreparationResult.Persisted;
    }

    public void CancelStopPreparation() => Interlocked.Increment(ref CancelCalls);

    public override Task InitializeAsync(IExtensionContext context, CancellationToken cancellationToken) =>
        base.InitializeAsync(context, cancellationToken);

    public const string StartFailureEnvironmentVariable = "EXUSIAI_R82_TEST_PLUGIN_START_FAILURE";
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // 仅r82可控启动失败负例：由测试进程设置，默认未设置，正常加载与停止行为不变。
        var controlledFailure = Environment.GetEnvironmentVariable(StartFailureEnvironmentVariable);
        if (!string.IsNullOrEmpty(controlledFailure))
            throw new InvalidOperationException(controlledFailure);
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref StopCalls);
        await StopGate.WaitAsync(cancellationToken);
        if (ThrowOnStop) throw new InvalidOperationException("fixture stop failure");
    }

    public IReadOnlyList<AvaloniaPageContribution> GetPages() =>
    [
        new("test.page", "测试页", "Page", static () => new TextBlock { Text = "测试页" })
    ];

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() => [];
}
