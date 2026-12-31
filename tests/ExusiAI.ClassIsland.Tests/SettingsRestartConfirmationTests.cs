using ClassIsland.Services;
using ClassIsland.Shared.Enums;
using ClassIsland.Views;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.ClassIsland.Tests;

public sealed class SettingsRestartConfirmationTests
{
    private sealed class AuthState
    {
        public SettingsAuthorizationContext Current = new(false, AuthorizeLevel.Admin, "policy-a");
        public Func<AuthorizeLevel, Task<bool>> Reply { get; set; } = _ => Task.FromResult(true);
    }

    private static SettingsAccessGate NewGate(AuthState state) => new(() => state.Current,
        level => state.Reply(level), NullLogger.Instance);

    [Fact]
    public async Task RevokedOrReplacedAuthorizationCannotApplyAnOldPrimaryConfirmation()
    {
        var state = new AuthState();
        var gate = NewGate(state);
        Assert.True(await gate.EnsureAuthorizedAsync());
        const long capturedIntent = 1;
        var currentIntent = 1;
        gate.Invalidate(); // 隐藏/离开会话：旧确认框迟到时同一意图也不再获权

        Assert.False(SettingsWindowNew.CanApplyConfirmedRestart(true, capturedIntent, currentIntent,
            gate.IsAuthorizedForCurrentContext()));

        // 新会话已重新验证，但它属于新的挂载意图，旧弹框的主按钮不能借用新授权。
        Assert.True(await gate.EnsureAuthorizedAsync());
        currentIntent++;
        Assert.True(gate.IsAuthorizedForCurrentContext());
        Assert.False(SettingsWindowNew.CanApplyConfirmedRestart(true, capturedIntent, currentIntent,
            gate.IsAuthorizedForCurrentContext()));
    }

    [Fact]
    public async Task PrimaryAppliesOnlyWithConfirmedResultCurrentIntentAndLiveAuthorization()
    {
        var state = new AuthState();
        var gate = NewGate(state);
        Assert.True(await gate.EnsureAuthorizedAsync());
        const long capturedIntent = 1;
        var currentIntent = 1;
        var authorized = gate.IsAuthorizedForCurrentContext();

        Assert.False(SettingsWindowNew.CanApplyConfirmedRestart(false, capturedIntent, currentIntent, authorized));
        Assert.False(SettingsWindowNew.CanApplyConfirmedRestart(false, capturedIntent, currentIntent, false));
        Assert.True(SettingsWindowNew.CanApplyConfirmedRestart(true, capturedIntent, currentIntent, authorized));
        gate.Invalidate();
        Assert.False(SettingsWindowNew.CanApplyConfirmedRestart(true, capturedIntent, currentIntent,
            gate.IsAuthorizedForCurrentContext()));
    }
}
