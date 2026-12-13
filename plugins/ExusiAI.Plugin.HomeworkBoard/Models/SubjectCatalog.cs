namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>一门固定科目：稳定 Id、显示名与主题色。</summary>
public sealed record SchoolSubject(string Id, string Name, string ColorHex);

/// <summary>
/// 九门固定科目与「九选六」约束。科目清单是插件本体的一部分，
/// 不与 ClassIsland 课表联动，保证展示内容不受课表临时变更影响。
/// </summary>
public static class SubjectCatalog
{
    /// <summary>一块大屏最多同时展示的科目数（适配高中选科六门）。</summary>
    public const int VisibleCount = 6;

    public static IReadOnlyList<SchoolSubject> All { get; } =
    [
        new("chinese", "语文", "#E96060"),
        new("math", "数学", "#5CA0F0"),
        new("english", "英语", "#6EC88C"),
        new("physics", "物理", "#E8A248"),
        new("chemistry", "化学", "#AC84E8"),
        new("biology", "生物", "#56C8C0"),
        new("history", "历史", "#D08A4A"),
        new("politics", "政治", "#C86A8E"),
        new("geography", "地理", "#6AA8D8"),
    ];

    public static SchoolSubject? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        foreach (var subject in All)
        {
            if (string.Equals(subject.Id, id, StringComparison.Ordinal))
            {
                return subject;
            }
        }

        return null;
    }

    public static bool IsKnown(string? id) => Find(id) is not null;

    /// <summary>把任意输入规整为「按科目表顺序、去重、最多 6 门」的列表。</summary>
    public static List<string> Normalize(IEnumerable<string>? ids)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        if (ids is not null)
        {
            foreach (var id in ids)
            {
                if (IsKnown(id))
                {
                    wanted.Add(id);
                }
            }
        }

        var result = new List<string>(VisibleCount);
        foreach (var subject in All)
        {
            if (wanted.Contains(subject.Id) && result.Count < VisibleCount)
            {
                result.Add(subject.Id);
            }
        }

        return result;
    }
}
