using System.Collections.Generic;

namespace ExusiAI.Plugin.RollCall;

internal sealed record RollCallRow(
    string Key,
    string Name,
    string StudentId,
    string ClassName,
    RollCallStatus Status,
    bool IsCurrent,
    bool ShowClass)
{
    public string StatusText => Status switch
    {
        RollCallStatus.Called => "已点到",
        RollCallStatus.Absent => "缺席",
        _ => "待点名"
    };

    public string Details
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(StudentId)) parts.Add("学号 " + StudentId);
            if (ShowClass && !string.IsNullOrWhiteSpace(ClassName)) parts.Add("班级 " + ClassName);
            return string.Join(" · ", parts);
        }
    }
}
