using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;
using ExusiAI.Plugin.HomeworkBoard.Storage;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard;

/// <summary>
/// 每日作业看板插件：向宿主贡献「每日作业」编辑页、「作业设置」页与一个托盘命令。
/// 数据完全本地保存，不声明任何权限。
/// </summary>
public sealed class HomeworkBoardPlugin : ExtensionPluginBase, IAvaloniaExtension, IExtensionStopPreparation
{
    private HomeworkBoardSession? session;
    private HomeworkBoardWindowHost? windows;
    private readonly string? dataRootForTests;

    public HomeworkBoardPlugin() { }

    internal HomeworkBoardPlugin(string dataRootForTests)
    {
        this.dataRootForTests = dataRootForTests;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var store = new HomeworkStore(dataRootForTests);
        var current = new HomeworkBoardSession(store, Context.Logger);
        current.Load();
        // 启动读取失败/只读/用备份修复过时绝不执行破坏性清理：先把现场留给用户确认与恢复。
        var startupReadable = current.DayLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing
            && current.SettingsLoadStatus is HomeworkReadStatus.Valid or HomeworkReadStatus.Missing
            && current.IsContentWritable && current.IsSettingsWritable
            && store.CorruptReads == 0 && store.Repairs == 0;
        var pruned = startupReadable ? store.Prune(protectedDate: current.CurrentDate) : 0;
        if (!startupReadable)
        {
            Context.Logger.Warning("Homework board prune skipped: startup read was not clean (corruptReads=" + store.CorruptReads
                + ", repairs=" + store.Repairs + ", dayStatus=" + current.DayLoadStatus + ", settingsStatus=" + current.SettingsLoadStatus + ").");
        }
        session = current;
        windows = new HomeworkBoardWindowHost(current);
        Context.Logger.Information(
            "Homework board started. Root=" + store.Root + ", pruned=" + pruned + ", subjects=" + current.Settings.VisibleSubjects.Count
            + ", pruneSummary=" + store.LastPruneSummary);
        // 读取失败与用备份修复主文件都必须留下痕迹：不然用户只会看到"数据没了"，
        // 或者根本不知道某天数据是刚从 .bak 救回来的。事后完全无法定位。
        if (store.CorruptReads > 0 || store.Repairs > 0)
        {
            Context.Logger.Warning(
                "Homework board read failures=" + store.CorruptReads
                + ", repaired=" + store.Repairs
                + ", lastRepair=" + (store.LastRepair ?? "none")
                + ", last=" + (store.LastCorruption ?? "unknown"));
        }
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        windows?.Dispose();
        windows = null;
        session?.Dispose();
        session = null;
        Context.Logger.Information("Homework board stopped.");
        return Task.CompletedTask;
    }

    /// <summary>宿主摘页/清实例前调用：冻结编辑、等待已排队保存并用最后提交快照立即落盘。</summary>
    public async Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        var current = session;
        if (current is null)
        {
            return ExtensionStopPreparationResult.NoChanges;
        }

        return await current.PrepareForStopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>失败、超时或宿主取消候选时解冻；成功提交后的调用不会解除冻结。</summary>
    public void CancelStopPreparation() => session?.CancelStopPreparation();

    public IReadOnlyList<AvaloniaPageContribution> GetPages()
    {
        var current = session ?? throw new InvalidOperationException("每日作业插件尚未启动。");
        // 编辑页的全屏按钮与托盘命令共用插件持有的同一个窗口宿主，不能各建一个。
        var host = windows ??= new HomeworkBoardWindowHost(current);
        return
        [
            new("homework-board.edit", "每日作业", "Education", () => new HomeworkEditorPage(current, host))
            {
                Section = "teaching",
                Order = 0,
            },
            // 独立作业设置路由保持用户可达（S38–S39）；编辑页底栏的『设置』弹层复用同一页面，
            // 不复制设置逻辑、不引入无选区目标的假富文本色板。
            new("homework-board.settings", "作业设置", "Settings", () => new HomeworkSettingsPage(current))
            {
                Section = "teaching",
                Order = 1,
            },
        ];
    }

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands()
    {
        var host = windows;
        if (host is null)
        {
            return [];
        }

        return
        [
            new("homework-board.fullscreen", "作业全屏看板", _ =>
            {
                host.Toggle();
                return Task.CompletedTask;
            }),
        ];
    }
}
