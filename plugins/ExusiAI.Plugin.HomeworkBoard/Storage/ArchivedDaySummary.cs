namespace ExusiAI.Plugin.HomeworkBoard.Storage;

/// <summary>历史留档条目摘要：只读，用于编辑页的「历史留档」列表。</summary>
public sealed record ArchivedDaySummary(DateOnly Date, int FilledSubjects, string Preview);
