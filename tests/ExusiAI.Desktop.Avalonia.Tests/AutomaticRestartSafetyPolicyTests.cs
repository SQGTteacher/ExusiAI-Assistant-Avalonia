namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>P1-1 保守闭环：未实现持久交接/就绪/一次性恢复前，自动重启必须保持禁用并给出手动指引。</summary>
public sealed class AutomaticRestartSafetyPolicyTests
{
    [Fact]
    public void AutomaticRestart_StaysDisabled_WithExplicitManualRecoveryInstructions()
    {
        Assert.False(App.AutomaticRestartEnabled,
            "只有补齐持久化交接记录、启动成功标记与一次性安全恢复并完成端到端验证后才能放开自动重启。");
        var message = App.AutomaticRestartDisabledMessage;
        Assert.Contains("暂时停用", message);
        Assert.Contains("持久交接", message);
        Assert.Contains("启动就绪", message);
        Assert.Contains("安全恢复", message);
        Assert.Contains("退出 ExusiAI", message);
        Assert.Contains("手动重新打开", message);
        Assert.Contains("未关闭当前窗口", message);
    }
}
