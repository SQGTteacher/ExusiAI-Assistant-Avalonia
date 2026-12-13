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

    public string Template { get; set; } = LayoutTemplates.SixRowsTwoColumns;

    /// <summary>全局字号倍率，0.6 - 1.6。</summary>
    public double FontScale { get; set; } = 1.0;

    /// <summary>全屏窗口落在第几块屏幕；无效时回退主屏。</summary>
    public int TargetScreenIndex { get; set; }

    /// <summary>退出全屏的方式：long-press / double-tap / both。</summary>
    public string ExitGesture { get; set; } = "long-press";

    /// <summary>展示模式下允许左右滑动切换日期。</summary>
    public bool AllowSwipeDate { get; set; } = true;

    /// <summary>展示模式下显示班级名与日期页眉。</summary>
    public bool ShowHeader { get; set; } = true;

    /// <summary>下次打开编辑页时回到上次的日期。</summary>
    public bool RememberLastDate { get; set; } = true;

    public string LastDate { get; set; } = string.Empty;

    [JsonIgnore]
    public IReadOnlyList<string> VisibleSubjects => SubjectCatalog.Normalize(EnabledSubjects);

    public void Normalize()
    {
        ClassName = (ClassName ?? string.Empty).Trim();
        Template = LayoutTemplates.Normalize(Template);
        EnabledSubjects = SubjectCatalog.Normalize(EnabledSubjects);
        if (EnabledSubjects.Count == 0)
        {
            EnabledSubjects = ["chinese", "math", "english", "physics", "chemistry", "biology"];
        }

        FontScale = double.IsFinite(FontScale) ? Math.Clamp(FontScale, 0.6, 1.6) : 1.0;
        if (TargetScreenIndex < 0)
        {
            TargetScreenIndex = 0;
        }

        ExitGesture = ExitGesture switch
        {
            "double-tap" => "double-tap",
            "both" => "both",
            _ => "long-press",
        };

        if (HomeworkDay.Parse(LastDate) is null)
        {
            LastDate = string.Empty;
        }
    }
}
