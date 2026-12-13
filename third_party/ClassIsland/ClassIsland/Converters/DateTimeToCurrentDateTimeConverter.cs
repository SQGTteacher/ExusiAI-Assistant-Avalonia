using System;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
namespace ClassIsland.Converters;

public static class DateTimeToCurrentDateTimeConverter
{
    public static DateTime Convert(DateTime dateTime)
    {
        // 停机或服务未就绪时 GetService 会抛 ArgumentException，而本方法会在绑定求值路径上被调用，
        // 异常一旦冒到解绑流程就会终止进程。取不到精确时钟时退回系统时间，语义等价且不会失败。
        var now = IAppHost.TryGetService<IExactTimeService>()?.GetCurrentLocalDateTime() ?? DateTime.Now;
        return new DateTime(now.Year, now.Month, now.Day, dateTime.Hour, dateTime.Minute,
            dateTime.Second);
    }
}