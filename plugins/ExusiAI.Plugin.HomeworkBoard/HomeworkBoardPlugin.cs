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
public sealed class HomeworkBoardPlugin : ExtensionPluginBase, IAvaloniaExtension
{
    private HomeworkBoardSession? session;
    private HomeworkBoardWindowHost? windows;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var store = new HomeworkStore();
        var current = new HomeworkBoardSession(store, Context.Logger);
        current.Load();
        var pruned = store.Prune();
        session = current;
        windows = new HomeworkBoardWindowHost(current);
        Context.Logger.Information(
            "Homework board started. Root=" + store.Root + ", pruned=" + pruned + ", subjects=" + current.Settings.VisibleSubjects.Count);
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

    public IReadOnlyList<AvaloniaPageContribution> GetPages()
    {
        var current = session ?? throw new InvalidOperationException("每日作业插件尚未启动。");
        return
        [
            new("homework-board.edit", "每日作业", "Education", () => new HomeworkEditorPage(current)),
            new("homework-board.settings", "作业设置", "Settings", () => new HomeworkSettingsPage(current)),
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
