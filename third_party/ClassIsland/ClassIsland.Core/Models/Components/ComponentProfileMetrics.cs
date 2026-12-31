using System.Collections.Generic;

namespace ClassIsland.Core.Models.Components;

/// <summary>
/// 组件方案的结构统计。只读取已加载的 <see cref="ComponentSettings.Children"/>，不判断组件是否被规则隐藏。
/// </summary>
public static class ComponentProfileMetrics
{
    /// <summary>统计一个组件方案里已加载的组件实例数；空方案返回 0。</summary>
    public static int CountInstances(ComponentProfile? profile) => CountInstances(profile?.Lines);

    /// <summary>递归统计各行已加载的组件实例；容器自身计 1，同一实例重复引用会重复计数。</summary>
    public static int CountInstances(IEnumerable<MainWindowLineSettings?>? lines)
    {
        if (lines is null)
            return 0;

        var count = 0;
        foreach (var line in lines)
        {
            if (line?.Children is not { } children)
                continue;

            var path = new HashSet<ComponentSettings>(ReferenceComparer.Instance);
            foreach (var component in children)
                count += CountInstance(component, path);
        }

        return count;
    }

    /// <summary>生成组件方案标题区的用量说明。</summary>
    public static string CreateSummary(int usedInstances, int availableTypes) =>
        $"已用 {usedInstances} 个组件实例 · 组件库 {availableTypes} 类可用";

    private static int CountInstance(ComponentSettings? component, HashSet<ComponentSettings> path)
    {
        if (component is null || !path.Add(component))
            return 0;

        try
        {
            var count = 1;
            if (component.Children is { } children)
            {
                foreach (var child in children)
                    count += CountInstance(child, path);
            }

            return count;
        }
        finally
        {
            // 同一条路径上只防环；同一实例在两个分支中仍分别计数。
            path.Remove(component);
        }
    }

    private sealed class ReferenceComparer : IEqualityComparer<ComponentSettings>
    {
        public static ReferenceComparer Instance { get; } = new();

        public bool Equals(ComponentSettings? x, ComponentSettings? y) => ReferenceEquals(x, y);

        public int GetHashCode(ComponentSettings obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
