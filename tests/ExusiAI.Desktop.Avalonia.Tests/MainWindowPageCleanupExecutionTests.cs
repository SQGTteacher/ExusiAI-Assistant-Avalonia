using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using ExusiAI.Extension.Avalonia;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>
/// P1-8 宿主清理真实方法的执行级夹具：不启动窗口或渲染器，仅给 MainWindow 的私有页面状态
/// 注入真实 Avalonia StackPanel/Control，直接调用原有的 TrimPageCache/RemovePluginPages。
/// 这不是完整窗口生命周期测试：导航/重建因没有窗口外壳抛出并被原方法捕获，托盘和窗口事件不在此范围。
/// </summary>
public sealed class MainWindowPageCleanupExecutionTests
{
    private const string Package = "test.pages";

    [Fact]
    public void RemoveCurrentPluginPage_Running_EvictsAndDisposesOldPage_ThenMountsCachedHome()
    {
        var fixture = new MainWindowCleanupFixture();
        var home = fixture.AddCachedPage("home", visible: false);
        var plugin = fixture.AddPluginPage(Package, "plugin-current", visible: true);
        fixture.SetCurrentTag("plugin-current");

        fixture.Window.RemovePluginPages(Package);

        Assert.Equal(1, plugin.DisposeCalls);
        Assert.DoesNotContain(plugin, fixture.Host.Children);
        Assert.DoesNotContain("plugin-current", fixture.PageCache.Keys);
        Assert.DoesNotContain("plugin-current", fixture.PageOrder);
        Assert.Empty(fixture.PluginPages.Keys);
        Assert.Equal("home", fixture.CurrentTag);
        Assert.Contains(home, fixture.Host.Children);
        Assert.True(home.IsVisible);
        Assert.Single(fixture.PageCache);
    }

    [Fact]
    public void RemovePluginPages_OnePageDisposeThrows_StillDisposesOthersAndFallsBackHome()
    {
        var fixture = new MainWindowCleanupFixture();
        var home = fixture.AddCachedPage("home", visible: false);
        var first = fixture.AddPluginPage(Package, "first", visible: true);
        var second = fixture.AddPluginPage(Package, "second", visible: false);
        first.ThrowOnDispose = true;
        fixture.SetCurrentTag("first");

        var exception = Record.Exception(() => fixture.Window.RemovePluginPages(Package));

        Assert.Null(exception);
        Assert.Equal(1, first.DisposeCalls);
        Assert.Equal(1, second.DisposeCalls);
        Assert.True(second.Disposed);
        Assert.DoesNotContain(first, fixture.Host.Children);
        Assert.DoesNotContain(second, fixture.Host.Children);
        Assert.Empty(fixture.PageCache.Keys.Except(["home"]));
        Assert.Equal("home", fixture.CurrentTag);
        Assert.Contains(home, fixture.Host.Children);
        Assert.True(home.IsVisible);
    }

    [Fact]
    public void RemoveNonCurrentPlugin_WhileAnotherIsShowing_DoesNotNavigateOrStartHome()
    {
        var fixture = new MainWindowCleanupFixture();
        var home = fixture.AddCachedPage("home", visible: false);
        var current = fixture.AddPluginPage("test.current", "current-route", visible: true);
        var other = fixture.AddPluginPage(Package, "other-route", visible: false);
        fixture.SetCurrentTag("current-route");
        var orderBefore = fixture.PageOrder.ToArray();

        fixture.Window.RemovePluginPages(Package);

        Assert.Equal(1, other.DisposeCalls);
        Assert.Equal(0, current.DisposeCalls);
        Assert.Equal("current-route", fixture.CurrentTag);
        Assert.True(current.IsVisible);
        Assert.False(home.IsVisible);
        Assert.Contains(home, fixture.Host.Children);
        Assert.Equal(orderBefore.Where(tag => tag != "other-route").ToArray(), fixture.PageOrder.ToArray());
    }

    [Fact]
    public void RemoveCurrentPluginPage_DuringShutdown_DoesNotCreateOrShowHomeFallback()
    {
        var fixture = new MainWindowCleanupFixture();
        var home = fixture.AddCachedPage("home", visible: false);
        var plugin = fixture.AddPluginPage(Package, "plugin-presentation-removed", visible: true);
        fixture.SetCurrentTag("plugin-presentation-removed");
        fixture.SetShutdownPhase(HostShutdownPhase.Stopping);

        fixture.Window.RemovePluginPages(Package);

        Assert.Equal(1, plugin.DisposeCalls);
        Assert.Null(fixture.CurrentTag);
        Assert.False(home.IsVisible);
        Assert.Contains(home, fixture.Host.Children);
        Assert.DoesNotContain(plugin, fixture.Host.Children);
        var onlyRemaining = Assert.Single(fixture.Host.Children);
        Assert.Same(home, onlyRemaining);
    }

    [Fact]
    public void TrimPageCache_VisibleEntryIsRequeuedAsMostRecent_NeverEvictedAndOrderHasNoDuplicate()
    {
        var fixture = new MainWindowCleanupFixture();
        var pages = Enumerable.Range(0, 12)
            .Select(index => fixture.AddCachedPage($"page-{index:D2}", visible: index == 0))
            .ToArray();

        fixture.TrimPageCache();

        Assert.Equal(0, pages[0].DisposeCalls);
        Assert.True(pages[0].IsVisible);
        Assert.Contains(pages[0], fixture.Host.Children);
        Assert.Contains("page-00", fixture.PageCache.Keys);
        Assert.Equal(10, fixture.PageCache.Count);
        Assert.Equal(10, fixture.PageOrder.Count);
        Assert.Equal(1, fixture.PageOrder.Count(tag => tag == "page-00"));
        Assert.Equal("page-00", fixture.PageOrder[^1]);
        Assert.Equal(1, pages[1].DisposeCalls);
        Assert.Equal(1, pages[2].DisposeCalls);
        Assert.Equal(0, pages[3].DisposeCalls);
        Assert.DoesNotContain(pages[1], fixture.Host.Children);
        Assert.DoesNotContain(pages[2], fixture.Host.Children);
    }

    [Fact]
    public void TrimPageCache_DisposeThrows_StillEvictsNextOldestAndLeavesConsistentCache()
    {
        var fixture = new MainWindowCleanupFixture();
        var pages = Enumerable.Range(0, 12)
            .Select(index => fixture.AddCachedPage($"old-{index:D2}", visible: false))
            .ToArray();
        pages[0].ThrowOnDispose = true;

        var exception = Record.Exception(fixture.TrimPageCache);

        Assert.Null(exception);
        Assert.Equal(1, pages[0].DisposeCalls);
        Assert.Equal(1, pages[1].DisposeCalls);
        Assert.True(pages[1].Disposed);
        Assert.False(fixture.PageCache.ContainsKey("old-00"));
        Assert.False(fixture.PageCache.ContainsKey("old-01"));
        Assert.Equal(10, fixture.PageCache.Count);
        Assert.Equal(10, fixture.PageOrder.Count);
        Assert.Equal(10, fixture.Host.Children.Count);
        Assert.DoesNotContain(pages[0], fixture.Host.Children);
        Assert.DoesNotContain(pages[1], fixture.Host.Children);
        Assert.Contains(pages[2], fixture.Host.Children);
    }

    [Fact]
    public void RemoveCurrentPluginPage_WhenHomeWasEvicted_CreatesAndMountsFreshHomeInsteadOfLeavingHostEmpty()
    {
        var fixture = new MainWindowCleanupFixture();
        fixture.SetPackages(Array.Empty<string>());
        var plugin = fixture.AddPluginPage(Package, "only-cached-route", visible: true);
        fixture.SetCurrentTag("only-cached-route");
        Assert.Single(fixture.Host.Children);
        Assert.False(fixture.PageCache.ContainsKey("home"));

        fixture.Window.RemovePluginPages(Package);

        Assert.Equal(1, plugin.DisposeCalls);
        Assert.DoesNotContain(plugin, fixture.Host.Children);
        var freshHome = Assert.Single(fixture.Host.Children);
        Assert.Equal("HomePage", freshHome.GetType().Name);
        Assert.True(freshHome.IsVisible);
        Assert.Equal("home", fixture.CurrentTag);
        Assert.Same(freshHome, Assert.Single(fixture.PageCache.Values));
        Assert.Equal("home", Assert.Single(fixture.PageOrder));
    }

    private sealed class TestPage(string tag) : Border, IDisposable
    {
        public string RouteTag { get; } = tag;
        public int DisposeCalls { get; private set; }
        public bool Disposed { get; private set; }
        public bool ThrowOnDispose { get; set; }

        public void Dispose()
        {
            DisposeCalls++;
            if (ThrowOnDispose)
                throw new InvalidOperationException($"Fictional page dispose failure: {RouteTag}");
            Disposed = true;
        }
    }

    private sealed class MainWindowCleanupFixture
    {
        public MainWindow Window { get; }
        public Panel Host { get; } = new StackPanel();
        public Dictionary<string, Control> PageCache { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> PageOrder { get; } = new();
        public IDictionary PluginPages { get; }
        private readonly Type registrationType;

        public MainWindowCleanupFixture()
        {
            Window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
            SetField("host", Host);
            SetField("pageCache", PageCache);
            SetField("pageOrder", PageOrder);
            var dictionary = typeof(MainWindow).GetField("pluginPages", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType;
            PluginPages = (IDictionary)Activator.CreateInstance(dictionary, new object[] { StringComparer.OrdinalIgnoreCase })!;
            SetField("pluginPages", PluginPages);
            registrationType = typeof(MainWindow).GetNestedType("PluginPageRegistration", BindingFlags.NonPublic)!;
            SetShutdownPhase(HostShutdownPhase.Running);
        }

        public string? CurrentTag => (string?)Field("currentTag").GetValue(Window);
        public void SetCurrentTag(string? tag) => Field("currentTag").SetValue(Window, tag);
        public void SetPackages(IReadOnlyList<string> packages) => SetField("packages", packages);
        public void SetShutdownPhase(HostShutdownPhase phase) =>
            typeof(MainWindow).GetField("<ShutdownPhase>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Window, phase);

        public TestPage AddCachedPage(string tag, bool visible)
        {
            var page = new TestPage(tag) { IsVisible = visible };
            PageCache.Add(tag, page);
            PageOrder.Add(tag);
            Host.Children.Add(page);
            return page;
        }

        public TestPage AddPluginPage(string packageId, string tag, bool visible)
        {
            var page = new TestPage(tag) { IsVisible = visible };
            var contribution = new AvaloniaPageContribution(tag, tag, "Document", () => page);
            var registration = Activator.CreateInstance(registrationType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { packageId, contribution }, null)!;
            PluginPages.Add(tag, registration);
            PageCache.Add(tag, page);
            PageOrder.Add(tag);
            Host.Children.Add(page);
            return page;
        }

        public void TrimPageCache() => typeof(MainWindow)
            .GetMethod("TrimPageCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Window, null);

        private void SetField(string name, object value) => Field(name).SetValue(Window, value);
        private FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    }
}
