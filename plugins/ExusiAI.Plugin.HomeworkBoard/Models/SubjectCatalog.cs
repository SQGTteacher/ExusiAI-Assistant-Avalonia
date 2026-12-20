namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>一门科目：稳定 Id、显示名与主题色。</summary>
public sealed record SchoolSubject(string Id, string Name, string ColorHex);

/// <summary>
/// 九门内置科目、「九选六」约束，以及用户改名/自定义科目的解析与校验。
/// 科目清单是插件本体的一部分，不与 ClassIsland 课表联动，保证展示内容不受课表临时变更影响。
/// 作业条目只认稳定 Id，因此改名、删除自定义科目都不会动到历史内容。
/// </summary>
public static class SubjectCatalog
{
    /// <summary>一块大屏最多同时展示的科目数（适配高中选科六门）。</summary>
    public const int VisibleCount = 6;

    /// <summary>科目显示名（内置改名或自定义名称）允许的最大字数。</summary>
    public const int MaxNameLength = 12;

    private const string CustomIdPrefix = "custom-";
    private const int CustomIdLength = 15;

    private static readonly string[] CustomColors =
    [
        "#D97A8C", "#7FB8A4", "#D9A05B", "#9B8AD9", "#5FA8D3", "#C58BC1",
    ];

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

    /// <summary>把任意输入规整为「按科目表顺序、去重、最多 6 门」的列表（仅内置九科，行为保持不变）。</summary>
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

    /// <summary>按当前设置解析科目表：九门内置（改过名的用改名）在前，自定义科目按添加顺序在后。</summary>
    public static IReadOnlyList<SchoolSubject> Resolve(BoardSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var customs = settings.CustomSubjects;
        var list = new List<SchoolSubject>(All.Count + (customs?.Count ?? 0));
        foreach (var subject in All)
        {
            var name = subject.Name;
            if (settings.SubjectNames is not null
                && settings.SubjectNames.TryGetValue(subject.Id, out var renamed)
                && !string.IsNullOrWhiteSpace(renamed))
            {
                name = renamed.Trim();
            }

            list.Add(subject with { Name = name });
        }

        if (customs is not null)
        {
            for (var i = 0; i < customs.Count; i++)
            {
                var custom = customs[i];
                if (custom is null || string.IsNullOrWhiteSpace(custom.Id) || string.IsNullOrWhiteSpace(custom.Name))
                {
                    continue;
                }

                list.Add(new SchoolSubject(custom.Id, custom.Name, CustomColors[i % CustomColors.Length]));
            }
        }

        return list;
    }

    /// <summary>按当前设置查找科目：内置（含改名）与自定义科目都认。</summary>
    public static SchoolSubject? Find(BoardSettings settings, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        foreach (var subject in Resolve(settings))
        {
            if (string.Equals(subject.Id, id, StringComparison.Ordinal))
            {
                return subject;
            }
        }

        return null;
    }

    public static bool IsKnown(BoardSettings settings, string? id) => Find(settings, id) is not null;

    public static string DisplayName(BoardSettings settings, string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        return Find(settings, id)?.Name ?? id;
    }

    /// <summary>
    /// 按当前设置归一启用科目：内置按科目表顺序在前，自定义按添加顺序在后；
    /// 去重、丢弃未知 id、最多 6 门。
    /// </summary>
    public static List<string> Normalize(BoardSettings settings, IEnumerable<string>? ids)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        if (ids is not null)
        {
            foreach (var id in ids)
            {
                if (IsKnown(settings, id))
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

        var customs = settings.CustomSubjects;
        if (customs is not null)
        {
            foreach (var custom in customs)
            {
                if (result.Count >= VisibleCount)
                {
                    break;
                }

                if (custom is not null && wanted.Contains(custom.Id) && !result.Contains(custom.Id))
                {
                    result.Add(custom.Id);
                }
            }
        }

        return result;
    }

    /// <summary>是否已有其他科目在用这个名字（去首尾空白，忽略大小写）。</summary>
    public static bool IsNameTaken(BoardSettings settings, string? name, string? exceptSubjectId)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        foreach (var subject in Resolve(settings))
        {
            if (string.Equals(subject.Id, exceptSubjectId, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(subject.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>改科目显示名。内置留空=恢复默认名；自定义不可为空。只改名字，不动 Id 与任何条目。</summary>
    public static bool TryRenameSubject(BoardSettings settings, string? subjectId, string? newName, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        error = null;
        if (Find(settings, subjectId) is null)
        {
            error = "找不到要改名的科目。";
            return false;
        }

        var name = (newName ?? string.Empty).Trim();
        var isBuiltin = Find(subjectId) is not null;
        if (name.Length == 0)
        {
            if (!isBuiltin)
            {
                error = "自定义科目的名称不能为空。";
                return false;
            }

            // 清空改名 = 恢复内置默认名；默认名也可能已被其他科目（改过名的或自定义的）占用，必须同样查重。
            var defaultName = Find(subjectId)!.Name;
            if (IsNameTaken(settings, defaultName, subjectId))
            {
                error = "已存在同名科目「" + defaultName + "」，请先给那个科目改名。";
                return false;
            }

            settings.SubjectNames?.Remove(subjectId!);
            return true;
        }

        if (name.Length > MaxNameLength)
        {
            error = "科目名最多 " + MaxNameLength + " 个字。";
            return false;
        }

        if (IsNameTaken(settings, name, subjectId))
        {
            error = "已存在同名科目「" + name + "」，请换一个名字。";
            return false;
        }

        if (isBuiltin)
        {
            settings.SubjectNames ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.Equals(name, Find(subjectId)!.Name, StringComparison.Ordinal))
            {
                settings.SubjectNames.Remove(subjectId!);
            }
            else
            {
                settings.SubjectNames[subjectId!] = name;
            }
        }
        else
        {
            var custom = settings.CustomSubjects?.FirstOrDefault(item => string.Equals(item.Id, subjectId, StringComparison.Ordinal));
            if (custom is null)
            {
                error = "找不到要改名的科目。";
                return false;
            }

            custom.Name = name;
        }

        return true;
    }

    /// <summary>新增自定义科目（不自动启用；到「启用科目」里勾选才会出现在看板）。</summary>
    public static bool TryAddCustomSubject(BoardSettings settings, string? rawName, out string newId, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        newId = string.Empty;
        error = null;
        var name = (rawName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            error = "请输入自定义科目的名称。";
            return false;
        }

        if (name.Length > MaxNameLength)
        {
            error = "科目名最多 " + MaxNameLength + " 个字。";
            return false;
        }

        if (IsNameTaken(settings, name, null))
        {
            error = "已存在同名科目「" + name + "」，请换一个名字。";
            return false;
        }

        settings.CustomSubjects ??= [];
        string id;
        do
        {
            id = CustomIdPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
        }
        while (Find(id) is not null || settings.CustomSubjects.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal)));

        settings.CustomSubjects.Add(new CustomSubject { Id = id, Name = name });
        newId = id;
        return true;
    }

    /// <summary>删除自定义科目：只从定义与启用列表移除，不碰任何一天的作业条目。内置科目不可删除。</summary>
    public static bool TryRemoveCustomSubject(BoardSettings settings, string? subjectId, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        error = null;
        if (string.IsNullOrEmpty(subjectId) || Find(subjectId) is not null)
        {
            error = "内置科目不能删除，只能改名或停用。";
            return false;
        }

        var custom = settings.CustomSubjects?.FirstOrDefault(item => string.Equals(item.Id, subjectId, StringComparison.Ordinal));
        if (custom is null)
        {
            error = "找不到要删除的自定义科目。";
            return false;
        }

        settings.CustomSubjects!.Remove(custom);
        settings.EnabledSubjects?.RemoveAll(id => string.Equals(id, subjectId, StringComparison.Ordinal));
        return true;
    }

    /// <summary>判断一个字符串是否为本插件生成的自定义科目 Id（custom- + 8 位小写十六进制）。</summary>
    internal static bool IsCustomSubjectId(string id)
    {
        if (id.Length != CustomIdLength || !id.StartsWith(CustomIdPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = CustomIdPrefix.Length; i < id.Length; i++)
        {
            var ch = id[i];
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}