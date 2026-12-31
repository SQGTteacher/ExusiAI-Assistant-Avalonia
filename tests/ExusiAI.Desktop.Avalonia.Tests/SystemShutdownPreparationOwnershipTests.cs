using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>
/// A4 所有权回归：系统注销的延期清理只撤销其自身登记。这里直接执行宿主真实方法；
/// 不启动窗口或完整 Avalonia 应用，不代替上游写冻结或真实 WM_QUERYENDSESSION/WM_ENDSESSION 验证。
/// </summary>
public sealed class SystemShutdownPreparationOwnershipTests
{
    [Fact]
    public void OldSystemShutdownTimer_CannotClearNewerWindowRequestOrItsMarker()
    {
        var window = NewWindow();
        var first = window.MarkSystemShutdownRequested();
        var second = window.MarkSystemShutdownRequested();

        Assert.True(second > first);
        Assert.False(window.ClearSystemShutdownRequestedIfStillRunning(first));
        Assert.True((bool)Field(window, "systemShutdownRequested").GetValue(window)!);
        Assert.Equal(second, (long)Field(window, "activeSystemShutdownRequestId").GetValue(window)!);

        Assert.True(window.ClearSystemShutdownRequestedIfStillRunning(second));
        Assert.False((bool)Field(window, "systemShutdownRequested").GetValue(window)!);
        Assert.False(window.ClearSystemShutdownRequestedIfStillRunning(second));

        var stopping = NewWindow();
        var committedRequest = stopping.MarkSystemShutdownRequested();
        Field(stopping, "<ShutdownPhase>k__BackingField").SetValue(stopping, HostShutdownPhase.Stopping);
        Assert.False(stopping.ClearSystemShutdownRequestedIfStillRunning(committedRequest));
        Assert.True((bool)Field(stopping, "systemShutdownRequested").GetValue(stopping)!);
    }

    [Fact]
    public void NonOwnerCancellation_DoesNotReleaseNewerPreparedFreeze()
    {
        var releases = 0;
        var host = NewHost(() => releases++);
        SetPrepared(host, operationId: 42, prepared: true);

        Assert.False(host.CancelSystemShutdownPreparation(41));
        Assert.False(host.CancelSystemShutdownPreparation(0));
        Assert.False(host.CancelSystemShutdownPreparation(-42));
        Assert.Equal(0, releases);
        Assert.Equal(42L, Field(host, "activeStopPreparationId").GetValue(host));
        Assert.True((bool)Field(host, "stopPrepared").GetValue(host)!);

        Assert.True(host.CancelSystemShutdownPreparation(42));
        Assert.Equal(1, releases);
        Assert.Equal(0L, Field(host, "activeStopPreparationId").GetValue(host));
        Assert.False((bool)Field(host, "stopPrepared").GetValue(host)!);
        Assert.False(host.CancelSystemShutdownPreparation(42));
        Assert.Equal(1, releases);
    }

    [Fact]
    public void OwnerCancellation_BeforePreparationConfirmed_ClearsOwnershipWithoutReleasingUnownedFreeze()
    {
        var releases = 0;
        var host = NewHost(() => releases++);
        SetPrepared(host, operationId: 43, prepared: false);

        Assert.True(host.CancelSystemShutdownPreparation(43));
        Assert.Equal(0, releases);
        Assert.Equal(0L, Field(host, "activeStopPreparationId").GetValue(host));
        Assert.False((bool)Field(host, "stopPrepared").GetValue(host)!);
    }

    [Fact]
    public void OwnerReleaseThrows_OwnershipStillCleared_AndRepeatedCancelDoesNotReleaseAgain()
    {
        var releases = 0;
        var host = NewHost(() => { releases++; throw new IOException("fictional release failure"); });
        SetPrepared(host, operationId: 44, prepared: true);

        var exception = Record.Exception(() => Assert.True(host.CancelSystemShutdownPreparation(44)));

        Assert.Null(exception);
        Assert.Equal(1, releases);
        Assert.Equal(0L, Field(host, "activeStopPreparationId").GetValue(host));
        Assert.False((bool)Field(host, "stopPrepared").GetValue(host)!);
        Assert.False(host.CancelSystemShutdownPreparation(44));
        Assert.Equal(1, releases);
    }

    private static MainWindow NewWindow()
    {
        var window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        Field(window, "<ShutdownPhase>k__BackingField").SetValue(window, HostShutdownPhase.Running);
        return window;
    }

    private static ClassIslandSessionHost NewHost(Action release) =>
        new(NullLogger.Instance, () => Task.CompletedTask, () => Task.CompletedTask, release);

    private static void SetPrepared(ClassIslandSessionHost host, long operationId, bool prepared)
    {
        Field(host, "activeStopPreparationId").SetValue(host, operationId);
        Field(host, "stopPrepared").SetValue(host, prepared);
    }

    private static FieldInfo Field(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
}
