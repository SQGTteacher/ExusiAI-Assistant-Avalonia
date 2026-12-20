namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>用户新增的自定义科目。Id 生成后不变，Name 可改；删除时不改动任何历史作业条目。</summary>
public sealed class CustomSubject
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}