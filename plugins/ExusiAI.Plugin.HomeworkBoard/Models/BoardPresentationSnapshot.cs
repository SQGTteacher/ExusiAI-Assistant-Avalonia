using ExusiAI.Plugin.HomeworkBoard.Layout;

namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>
/// 一次看板呈现所需的全部可变输入，在会话锁内复制。导出只读本对象，不再读取实时 Day/Settings/CurrentDate。
/// </summary>
internal sealed record BoardPresentationSnapshot(
    DateOnly Date,
    IReadOnlyList<BoardItem> Items,
    string Template,
    double FontScale,
    bool ShowHeader,
    bool ShowExitButton,
    bool AllowSwipeDate,
    int TargetScreenIndex,
    string ClassName);
