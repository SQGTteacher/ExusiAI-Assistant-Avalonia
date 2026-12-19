using ExusiAI.Plugin.HomeworkBoard.Layout;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class SwipeGestureTests
{
    [Theory]
    [InlineData(-200, 0, 1)]
    [InlineData(200, 0, -1)]
    [InlineData(-120, 90, 1)]
    [InlineData(120, -90, -1)]
    public void HorizontalSwipesSwitchDates(double dx, double dy, int expected)
    {
        Assert.Equal(expected, SwipeGesture.DateDelta(dx, dy));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(79, 0)]
    [InlineData(-79, 10)]
    [InlineData(-120, 120)]
    [InlineData(120, -200)]
    public void ShortOrVerticalMovesAreIgnored(double dx, double dy)
    {
        Assert.Equal(0, SwipeGesture.DateDelta(dx, dy));
    }

    [Fact]
    public void InvalidNumbersAreIgnored()
    {
        Assert.Equal(0, SwipeGesture.DateDelta(double.NaN, 0));
        Assert.Equal(0, SwipeGesture.DateDelta(0, double.PositiveInfinity));
    }

    [Fact]
    public void ExactlyAtThresholdCounts()
    {
        Assert.Equal(1, SwipeGesture.DateDelta(-SwipeGesture.DistanceThreshold, 0));
        Assert.Equal(-1, SwipeGesture.DateDelta(SwipeGesture.DistanceThreshold, 0));
    }
}
