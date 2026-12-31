using System.Collections.ObjectModel;
using ClassIsland.Core.Abstractions.Models;
using ClassIsland.Core.Models.Components;

namespace ExusiAI.ClassIsland.Tests;

public sealed class ComponentProfileMetricsTests
{
    [Fact]
    public void MissingOrEmptyProfileCountsZero()
    {
        Assert.Equal(0, ComponentProfileMetrics.CountInstances((ComponentProfile?)null));
        Assert.Equal(0, ComponentProfileMetrics.CountInstances(new ComponentProfile()));
        Assert.Equal(0, ComponentProfileMetrics.CountInstances(new ComponentProfile { Lines = null! }));
        Assert.Equal(0, ComponentProfileMetrics.CountInstances(new MainWindowLineSettings?[]
        {
            null,
            new() { Children = null! }
        }));
    }

    [Fact]
    public void CountsDirectNestedHiddenAndRepeatedInstances()
    {
        var leaf = new ComponentSettings { Id = "not-registered", HideOnRule = true };
        var innerContainer = new ComponentSettings
        {
            Settings = new TestContainerSettings { Children = { leaf } }
        };
        var outerContainer = new ComponentSettings
        {
            Settings = new TestContainerSettings { Children = { innerContainer, leaf } }
        };
        var profile = new ComponentProfile
        {
            Lines =
            {
                new MainWindowLineSettings { Children = { outerContainer, leaf } },
                new MainWindowLineSettings { Children = { new ComponentSettings() } }
            }
        };

        // outer(1) + inner(1) + inner 的 leaf(1) + outer 直接 leaf(1) + 第一行 leaf(1) + 第二行组件(1)
        Assert.Equal(6, ComponentProfileMetrics.CountInstances(profile));
    }

    [Fact]
    public void CyclicReferenceDoesNotRecurseForever()
    {
        var containerSettings = new TestContainerSettings();
        var component = new ComponentSettings { Settings = containerSettings };
        containerSettings.Children.Add(component);
        var profile = new ComponentProfile
        {
            Lines = { new MainWindowLineSettings { Children = { component } } }
        };

        Assert.Equal(1, ComponentProfileMetrics.CountInstances(profile));
    }

    [Fact]
    public void SummaryUsesExactWordingAndZeroIsNormal()
    {
        Assert.Equal("已用 0 个组件实例 · 组件库 0 类可用", ComponentProfileMetrics.CreateSummary(0, 0));
        Assert.Equal("已用 6 个组件实例 · 组件库 12 类可用", ComponentProfileMetrics.CreateSummary(6, 12));
    }

    private sealed class TestContainerSettings : IComponentContainerSettings
    {
        public ObservableCollection<ComponentSettings> Children { get; set; } = [];
    }
}
