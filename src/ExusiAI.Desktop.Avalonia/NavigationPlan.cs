using System;
using System.Collections.Generic;
using System.Linq;

namespace ExusiAI.Desktop.Avalonia;

internal enum NavigationNodeKind
{
    Separator,
    Header,
    Item,
}

/// <summary>导航栏的一行：分隔线、分组标题或可点击的导航项。</summary>
internal sealed record NavigationNode(
    NavigationNodeKind Kind,
    string? Text = null,
    string? Tag = null,
    string? IconSymbol = null);

/// <summary>导航条目的静态描述；内置页与插件贡献共用同一套分组/排序规则。</summary>
internal sealed record NavigationEntry(
    string Tag,
    string Title,
    string? IconSymbol,
    string Section,
    int Order = 0,
    bool Hidden = false);

internal static class NavigationSections
{
    public const string Pinned = "__pinned";
    public const string Teaching = "teaching";
    public const string Management = "management";
    public const string Developer = "developer";
    public const string System = "system";
    public const string Other = "other";

    private static readonly (string Id, string Title)[] Layout =
    [
        (Teaching, "教学工具"),
        (Management, "管理"),
        (Developer, "开发工具"),
        (System, "系统"),
        (Other, "插件"),
    ];

    public static string Normalize(string? section)
    {
        if (string.IsNullOrWhiteSpace(section))
        {
            return Other;
        }

        return section.Trim().ToLowerInvariant() switch
        {
            Teaching => Teaching,
            Management => Management,
            Developer => Developer,
            System => System,
            Pinned => Pinned,
            _ => Other,
        };
    }

    /// <summary>分组顺序与标题；测试也使用同一份定义。</summary>
    public static IReadOnlyList<(string Id, string Title)> Ordered => Layout;
}

internal static class NavigationPlanner
{
    /// <summary>
    /// 把内置与插件条目排成最终的导航行。固定项（首页）不带头，其它分组前加分隔线和标题；
    /// 隐藏的条目（ParentTag 非空）不产生导航行，但宿主仍保留它的路由。
    /// </summary>
    public static IReadOnlyList<NavigationNode> Build(IEnumerable<NavigationEntry> entries)
    {
        var visible = entries.Where(entry => !entry.Hidden).ToList();
        var nodes = new List<NavigationNode>();

        foreach (var pinned in visible
                     .Where(entry => NavigationSections.Normalize(entry.Section) == NavigationSections.Pinned)
                     .OrderBy(entry => entry.Order)
                     .ThenBy(entry => entry.Tag, StringComparer.OrdinalIgnoreCase))
        {
            nodes.Add(new NavigationNode(NavigationNodeKind.Item, pinned.Title, pinned.Tag, pinned.IconSymbol));
        }

        foreach (var (id, title) in NavigationSections.Ordered)
        {
            var group = visible
                .Where(entry => NavigationSections.Normalize(entry.Section) == id)
                .OrderBy(entry => entry.Order)
                .ThenBy(entry => entry.Tag, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (group.Count == 0)
            {
                continue;
            }

            if (nodes.Count > 0)
            {
                nodes.Add(new NavigationNode(NavigationNodeKind.Separator));
            }

            nodes.Add(new NavigationNode(NavigationNodeKind.Header, Text: title));
            foreach (var entry in group)
            {
                nodes.Add(new NavigationNode(NavigationNodeKind.Item, entry.Title, entry.Tag, entry.IconSymbol));
            }
        }

        return nodes;
    }
}
