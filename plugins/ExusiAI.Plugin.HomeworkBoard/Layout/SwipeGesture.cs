namespace ExusiAI.Plugin.HomeworkBoard.Layout;

/// <summary>
/// 看板全屏时的水平滑动判定：与手势事件解耦，可直接单测。
/// 约定左滑（dx 为负）切到下一天，右滑切到上一天。
/// </summary>
public static class SwipeGesture
{
    /// <summary>判定为一次切日滑动所需的最小水平位移（DIP）。</summary>
    public const double DistanceThreshold = 80;

    /// <summary>返回切日增量（+1 / -1），不构成滑动时返回 0。</summary>
    public static int DateDelta(double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy))
        {
            return 0;
        }

        if (Math.Abs(dx) < DistanceThreshold || Math.Abs(dx) <= Math.Abs(dy))
        {
            return 0;
        }

        return dx < 0 ? 1 : -1;
    }
}
