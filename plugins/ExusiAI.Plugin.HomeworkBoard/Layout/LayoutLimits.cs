namespace ExusiAI.Plugin.HomeworkBoard.Layout;

/// <summary>排版预算。测量工作量按提交给测量器的 UTF-16 单元累计，包含失败的字号尝试和每次分页测量。</summary>
public sealed record LayoutLimits(int MaxPages = 200, long MaxMeasuredUnits = 2_000_000)
{
    public LayoutLimits Validate()
    {
        if (MaxPages < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPages));
        }

        if (MaxMeasuredUnits < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxMeasuredUnits));
        }

        return this;
    }
}

/// <summary>排版是否可完整呈现；只有 Complete 可以进入显示或导出发布。</summary>
public enum BoardLayoutStatus
{
    Complete,
    Unpresentable,
    LimitExceeded,
}

/// <summary>各条横向导航路径共用的纯决策，不依赖 Avalonia 控件。</summary>
public enum BoardNavigationAction
{
    None,
    PreviousPage,
    NextPage,
    PreviousDate,
    NextDate,
}

public static class BoardNavigation
{
    public static BoardNavigationAction ResolveHorizontal(
        int pageCount,
        int pageIndex,
        int delta,
        bool allowSwipeDate,
        DateOnly date)
    {
        if (delta == 0)
        {
            return BoardNavigationAction.None;
        }

        var direction = delta < 0 ? -1 : 1;
        if (pageCount > 1)
        {
            var target = Math.Clamp(pageIndex + direction, 0, pageCount - 1);
            if (target == pageIndex)
            {
                return BoardNavigationAction.None;
            }

            return direction < 0 ? BoardNavigationAction.PreviousPage : BoardNavigationAction.NextPage;
        }

        if (!allowSwipeDate || !HomeworkBoardSession.TryMoveDate(date, direction, out _))
        {
            return BoardNavigationAction.None;
        }

        return direction < 0 ? BoardNavigationAction.PreviousDate : BoardNavigationAction.NextDate;
    }
}
