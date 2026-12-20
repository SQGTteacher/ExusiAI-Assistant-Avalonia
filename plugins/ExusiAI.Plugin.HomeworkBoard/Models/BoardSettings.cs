using System.Text.Json.Serialization;

namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>插件级设置，跨日期复用。</summary>
public sealed class BoardSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string ClassName { get; set; } = string.Empty;

    /// <summary>启用的科目（最多 6 门，顺序即展示顺序的一部分）。</summary>
    public List<string> EnabledSubjects { get; set; } =
        ["chinese", "math", "english", "physics", "chemistry", "biology"];

    /// <summary>内置科目的改名表（内置 id → 显示名）；没有条目时用目录里的默认名。</summary>
    public Dictionary<string, string> SubjectNames { get; set; } = new(StringComparer.Ordinal);

    /// <summary>用户新增的自定义科目；Id 生成后不变，展示时排在九门内置科目之后。</summary>
    public List<CustomSubject> CustomSubjects { get; set; } = [];

    public string Template { get; set; } = LayoutTemplates.SixRowsTwoColumns;

    /// <summary>全局字号倍率，0.6 - 1.6。</summary>
    public double FontScale { get; set; } = 1.0;

    /// <summary>全屏窗口落在第几块屏幕；无效时回退主屏。</summary>
    public int TargetScreenIndex { get; set; }

    /// <summary>全屏展示时把看板窗口置顶。</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>全屏时显示右下角的退出按钮；关闭后仍可按 Esc 退出。</summary>
    public bool ShowExitButton { get; set; } = true;

    /// <summary>展示模式下允许左右滑动切换日期。</summary>
    public bool AllowSwipeDate { get; set; } = true;

    /// <summary>展示模式下显示班级名与日期页眉。</summary>
    public bool ShowHeader { get; set; } = true;

    /// <summary>下次打开编辑页时回到上次的日期。</summary>
    public bool RememberLastDate { get; set; } = true;

    public string LastDate { get; set; } = string.Empty;

    [JsonIgnore]
    public IReadOnlyList<string> VisibleSubjects => SubjectCatalog.Normalize(this, EnabledSubjects);

    public void Normalize()
    {
        ClassName = (ClassName ?? string.Empty).Trim();
        Template = LayoutTemplates.Normalize(Template);
        NormalizeSubjects();
        EnabledSubjects = SubjectCatalog.Normalize(this, EnabledSubjects);
        if (EnabledSubjects.Count == 0)
        {
            EnabledSubjects = ["chinese", "math", "english", "physics", "chemistry", "biology"];
        }

        FontScale = double.IsFinite(FontScale) ? Math.Clamp(FontScale, 0.6, 1.6) : 1.0;
        if (TargetScreenIndex < 0)
        {
            TargetScreenIndex = 0;
        }

        if (HomeworkDay.Parse(LastDate) is null)
        {
            LastDate = string.Empty;
        }
    }

    /// <summary>
    /// 结构修复科目改名与自定义科目：丢弃非内置改名键、空白/超长/等于默认名的改名、
    /// 非法或重复 id 的自定义科目、名字为空的项。重名只在运行时入口被拒绝，这里不静默删除用户数据。
    /// </summary>
    private void NormalizeSubjects()
    {
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (SubjectNames is not null)
        {
            foreach (var subject in SubjectCatalog.All)
            {
                if (!SubjectNames.TryGetValue(subject.Id, out var value))
                {
                    continue;
                }

                var name = (value ?? string.Empty).Trim();
                if (name.Length == 0 || name.Length > SubjectCatalog.MaxNameLength
                    || string.Equals(name, subject.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                renames[subject.Id] = name;
            }
        }

        SubjectNames = renames;

        var customs = new List<CustomSubject>();
        if (CustomSubjects is not null)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var custom in CustomSubjects)
            {
                if (custom is null)
                {
                    continue;
                }

                var id = (custom.Id ?? string.Empty).Trim();
                var name = (custom.Name ?? string.Empty).Trim();
                if (!SubjectCatalog.IsCustomSubjectId(id)
                    || name.Length == 0 || name.Length > SubjectCatalog.MaxNameLength
                    || SubjectCatalog.Find(id) is not null || !ids.Add(id))
                {
                    continue;
                }

                custom.Id = id;
                custom.Name = name;
                customs.Add(custom);
            }
        }

        CustomSubjects = customs;
    }
}
