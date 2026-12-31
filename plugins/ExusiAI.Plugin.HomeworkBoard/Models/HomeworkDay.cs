using System.Text.Json.Serialization;

namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>一段带格式的作业文字；空样式表示继承全局默认。</summary>
public sealed class RichRun
{
    public string Text { get; set; } = string.Empty;

    public bool Bold { get; set; }

    /// <summary>十六进制颜色，如 #FFB74D；为空表示使用默认前景色。</summary>
    public string? Color { get; set; }

    /// <summary>高亮底色；为空表示无高亮。</summary>
    public string? Highlight { get; set; }

    /// <summary>相对全局基准字号的倍率，1.0 表示跟随。</summary>
    public double Scale { get; set; } = 1.0;
}

/// <summary>某一天的某一门科目作业。</summary>
public sealed class HomeworkEntry
{
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>是否出现在展示看板上；未启用科目的草稿可以保留但不展示。</summary>
    public bool Visible { get; set; } = true;

    public List<RichRun> Runs { get; set; } = [];

    [JsonIgnore]
    public string PlainText
    {
        get
        {
            if (Runs.Count == 0)
            {
                return string.Empty;
            }

            var builder = new System.Text.StringBuilder();
            foreach (var run in Runs)
            {
                builder.Append(run.Text);
            }

            return builder.ToString();
        }
    }
}

/// <summary>一天的作业板数据，按 yyyy-MM-dd 一天一个文件。</summary>
public sealed class HomeworkDay
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string Date { get; set; } = string.Empty;

    public string ClassName { get; set; } = string.Empty;

    public string Template { get; set; } = LayoutTemplates.SixRowsTwoColumns;

    public DateTimeOffset UpdatedAt { get; set; }

    public List<HomeworkEntry> Entries { get; set; } = [];

    public static HomeworkDay Create(DateOnly date, string className, IEnumerable<string> enabledSubjects, string template)
    {
        var day = new HomeworkDay
        {
            Date = Format(date),
            ClassName = className,
            Template = LayoutTemplates.Normalize(template),
        };
        day.EnsureEntries(enabledSubjects);
        return day;
    }

    public static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public static DateOnly? Parse(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date)
            ? date
            : null;

    public HomeworkEntry? Entry(string subjectId)
    {
        foreach (var entry in Entries)
        {
            if (string.Equals(entry.SubjectId, subjectId, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// 保证每个启用科目都有条目，顺序与传入的启用列表一致（Settings.VisibleSubjects 已按
    /// 「内置科目表顺序 → 自定义科目」归一）；未启用的条目保留（不丢历史数据）。
    /// </summary>
    public void EnsureEntries(IEnumerable<string> enabledSubjects)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (enabledSubjects is not null)
        {
            foreach (var subjectId in enabledSubjects)
            {
                if (!string.IsNullOrWhiteSpace(subjectId) && seen.Add(subjectId))
                {
                    ordered.Add(subjectId);
                }
            }
        }
        // 正式读取先验证，不会把重复/空条目静默合并后丢掉后项；这里仍拒绝被调用方手工制造的坏结构。
        var existing = new Dictionary<string, HomeworkEntry>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.SubjectId))
                throw new InvalidOperationException("作业条目包含空元素或空科目键。");
            if (!existing.TryAdd(entry.SubjectId, entry))
                throw new InvalidOperationException("作业条目包含重复科目键：" + entry.SubjectId);
        }

        var rebuilt = new List<HomeworkEntry>(ordered.Count + (Entries.Count - existing.Count));
        foreach (var subjectId in ordered)
        {
            if (existing.Remove(subjectId, out var entry))
            {
                rebuilt.Add(entry);
            }
            else
            {
                rebuilt.Add(new HomeworkEntry { SubjectId = subjectId });
            }
        }

        // 未启用但已有内容的条目追加到末尾，避免误删老师写过的草稿。
        foreach (var entry in Entries)
        {
            if (existing.Remove(entry.SubjectId))
            {
                rebuilt.Add(entry);
            }
        }

        Entries = rebuilt;
        Template = LayoutTemplates.Normalize(Template);
    }
}
