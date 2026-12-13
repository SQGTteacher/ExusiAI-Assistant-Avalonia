using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 启动阶段计时。只在关键节点记录时间戳，最后输出一行汇总，用于把
/// "进程启动 → 首次可交互 → 教学服务就绪"拆开定位瓶颈。
/// 开销只有几次 Stopwatch 读取，不参与任何业务逻辑，也不写盘。
/// </summary>
internal static class StartupTrace
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly List<(string Name, long Ms)> Marks = new();
    private static bool reported;

    public static void Mark(string name)
    {
        lock (Marks)
        {
            Marks.Add((name, Clock.ElapsedMilliseconds));
        }
    }

    /// <summary>输出一次汇总；重复调用无效。调用点应选在"教学服务全部就绪"之后。</summary>
    public static void ReportOnce()
    {
        string line;
        lock (Marks)
        {
            if (reported)
            {
                return;
            }

            reported = true;
            var builder = new StringBuilder("[startup]");
            long previous = 0;
            foreach (var (name, ms) in Marks)
            {
                builder.Append(' ').Append(name).Append('=').Append(ms).Append("ms");
                if (ms > previous)
                {
                    builder.Append("(+").Append(ms - previous).Append(')');
                }

                previous = ms;
            }

            builder.Append(" total=").Append(Clock.ElapsedMilliseconds).Append("ms");
            line = builder.ToString();
        }

        App.Logger?.LogInformation("{StartupTrace}", line);
    }
}
