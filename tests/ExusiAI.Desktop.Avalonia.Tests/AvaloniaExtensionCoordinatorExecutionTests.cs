using System.Runtime.CompilerServices;
using Avalonia.Controls;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>
/// P1-8 执行级回归：直接驱动真实协调器同步引擎，注入调度空档内同 ID 换实例、注册中转停、
/// 页面冲突、托盘瞬时失败和 Dispose 抛错；不启动真实窗口，不假设旧页面引用会自行消失。
/// </summary>
public sealed class AvaloniaExtensionCoordinatorExecutionTests
{
    private const string Package = "demo.plugin";

    [Fact]
    public void StopAndRestartBeforeNextSync_SameTag_ReplacesOldPagesAndTrayWithOnlyNewInstance()
    {
        var source = new FakeSource();
        var oldExtension = new FakeExtension("旧实例",
            [Page("shared-route", "旧页面")], [Tray("shared-command", "旧命令")]);
        source.Set(new AvaloniaContributionOffer(Package, oldExtension, oldExtension));
        var host = new FakeHost();
        using var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);
        Assert.Single(host.PageBindings, binding => ReferenceEquals(binding.Contribution, oldExtension.Pages[0]));
        Assert.Single(host.TrayBindings, binding => binding.Id == "shared-command" && binding.Title == "旧命令");

        // 模拟 UI 调度暂停：停止→再次启用已完成，运行时只保留新实例，随后才恢复一次协调。
        host.Operations.Clear();
        var newExtension = new FakeExtension("新实例",
            [Page("shared-route", "新页面")], [Tray("shared-command", "新命令")]);
        source.Set(new AvaloniaContributionOffer(Package, newExtension, newExtension));
        coordinator.SynchronizeForTests();

        var page = Assert.Single(host.PageBindings);
        Assert.Same(newExtension.Pages[0], page.Contribution);
        Assert.Equal("新页面", page.Contribution.Title);
        var tray = Assert.Single(host.TrayBindings);
        Assert.Equal("新命令", tray.Title);
        Assert.DoesNotContain(host.PageBindings, binding => ReferenceEquals(binding.Contribution, oldExtension.Pages[0]));
        Assert.True(host.Operations.IndexOf("pages-:" + Package) < host.Operations.IndexOf("page+:" + Package + ":shared-route"));
        Assert.True(host.Operations.IndexOf("trays-:" + Package) < host.Operations.IndexOf("tray+:" + Package + ":shared-command"));
        Assert.Equal(1, source.SubscribeCount);
        Assert.Equal(0, source.UnsubscribeCount);

        coordinator.SynchronizeForTests();
        Assert.Single(host.PageBindings);
        Assert.Single(host.TrayBindings);
    }

    [Fact]
    public void InstanceStopsOrReplacedDuringGetPages_StaleMountRolledBack_NextSyncMountsNewOnly()
    {
        var source = new FakeSource();
        var newExtension = new FakeExtension("新实例", [Page("route", "新页面")], [Tray("cmd-new", "新命令")]);
        var oldExtension = new FakeExtension("旧实例", [Page("route", "旧页面")], [Tray("cmd-old", "旧命令")]);
        oldExtension.OnGetPages = () => source.Set(new AvaloniaContributionOffer(Package, newExtension, newExtension));
        source.Set(new AvaloniaContributionOffer(Package, oldExtension, oldExtension));
        var host = new FakeHost();

        using var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);

        Assert.Empty(host.PageBindings);
        Assert.Empty(host.TrayBindings);
        Assert.Contains("page+:" + Package + ":route", host.Operations);
        Assert.Contains("trays-:" + Package, host.Operations);

        coordinator.SynchronizeForTests();
        Assert.Same(newExtension.Pages[0], Assert.Single(host.PageBindings).Contribution);
        Assert.Equal("新命令", Assert.Single(host.TrayBindings).Title);
        Assert.DoesNotContain(host.TrayBindings, binding => binding.Title == "旧命令");
    }

    [Fact]
    public void ConflictingSecondPage_RollsBackFirstPage_AndRegistrationCanRetryAfterConflictClears()
    {
        var source = new FakeSource();
        var extension = new FakeExtension("实例",
            [Page("first", "第一页"), Page("conflict", "第二页")], [Tray("cmd-one", "命令一"), Tray("cmd-two", "命令二")]);
        source.Set(new AvaloniaContributionOffer(Package, extension, extension));
        var host = new FakeHost { RejectTag = "conflict" };

        using var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);

        Assert.Empty(host.PageBindings);
        Assert.Empty(host.TrayBindings);
        Assert.Contains("pages-:" + Package, host.Operations);
        Assert.Equal(0, host.AddTrayCalls);

        host.RejectTag = null;
        coordinator.SynchronizeForTests();
        Assert.Equal(2, host.PageBindings.Count);
        Assert.Equal(2, host.TrayBindings.Count);
        Assert.Equal(1, host.AddTrayCalls); // 一次调用提交两条命令，不是两条各调用一次。
        Assert.Equal(4, host.AddPageCalls); // 失败尝试两次（接受第一页、拒绝第二页）+ 重试两次。
        coordinator.SynchronizeForTests();
        Assert.Equal(2, host.PageBindings.Count);
        Assert.Equal(2, host.TrayBindings.Count);
        Assert.Equal(1, host.AddTrayCalls);
        Assert.Equal(4, host.AddPageCalls);
    }

    [Fact]
    public void TrayUnavailable_TransientFailureKeepingPending_RetriesNextNotificationWithoutDuplicates()
    {
        var source = new FakeSource();
        var extension = new FakeExtension("实例", [Page("route", "页面")], [Tray("cmd", "命令")]);
        source.Set(new AvaloniaContributionOffer(Package, extension, extension));
        var host = new FakeHost { TrayReady = false };

        using var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);
        Assert.Single(host.PageBindings);
        Assert.Empty(host.TrayBindings);
        Assert.Equal(2, host.AddTrayCalls); // 首次挂载 + 同一轮 pending 重试，都不就绪。

        host.TrayReady = true;
        extension.ThrowGettingTray = true;
        coordinator.SynchronizeForTests(); // pending 重试瞬时失败，必须保留待办。
        Assert.Empty(host.TrayBindings);
        Assert.Equal(2, host.AddTrayCalls);

        extension.ThrowGettingTray = false;
        coordinator.SynchronizeForTests();
        var tray = Assert.Single(host.TrayBindings);
        Assert.Equal("cmd", tray.Id);
        Assert.Equal("命令", tray.Title);
        var callsAfterMount = host.AddTrayCalls;
        Assert.Equal(3, callsAfterMount);

        coordinator.SynchronizeForTests();
        Assert.Single(host.TrayBindings);
        Assert.Equal(callsAfterMount, host.AddTrayCalls);
        Assert.Single(host.PageBindings);
        Assert.Equal(1, host.AddPageCalls);
    }

    [Fact]
    public void Dispose_ContinuesOtherCleanupWhenRemovingOnePageThrows_UnsubscribesAndIgnoresLateSync()
    {
        var source = new FakeSource();
        var bad = new FakeExtension("坏清理实例", [Page("bad-route", "坏页")], [Tray("bad-cmd", "坏命令")]);
        var good = new FakeExtension("好实例", [Page("good-route", "好页")], [Tray("good-cmd", "好命令")]);
        source.Set(new AvaloniaContributionOffer("bad.package", bad, bad), new AvaloniaContributionOffer("good.package", good, good));
        var host = new FakeHost { ThrowOnRemovePagesForPackage = "bad.package" };
        var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);
        Assert.Equal(2, host.PageBindings.Count);
        Assert.Equal(2, host.TrayBindings.Count);
        host.Operations.Clear();

        coordinator.Dispose();

        Assert.DoesNotContain(host.TrayBindings, binding => binding.PackageId == "bad.package");
        Assert.DoesNotContain(host.PageBindings, binding => binding.PackageId == "good.package");
        Assert.DoesNotContain(host.TrayBindings, binding => binding.PackageId == "good.package");
        Assert.Contains("pages-:bad.package", host.Operations);
        Assert.Contains("trays-:bad.package", host.Operations);
        Assert.Contains("pages-:good.package", host.Operations);
        Assert.Contains("trays-:good.package", host.Operations);
        Assert.Equal(1, source.UnsubscribeCount);
        var addsAtDispose = host.AddPageCalls;

        source.Set(new AvaloniaContributionOffer("late.package", good, good));
        coordinator.SynchronizeForTests();
        coordinator.Dispose();
        Assert.Equal(addsAtDispose, host.AddPageCalls);
        Assert.DoesNotContain(host.PageBindings, binding => binding.PackageId == "late.package");
        Assert.Equal(1, source.UnsubscribeCount);
    }

    [Fact]
    public void PendingTrayFromOldInstance_IsDiscardedBeforeReplacement_SoOnlyNewTrayMounts()
    {
        var source = new FakeSource();
        var oldExtension = new FakeExtension("旧实例", [Page("route", "旧页")], [Tray("old-cmd", "旧命令")]);
        source.Set(new AvaloniaContributionOffer(Package, oldExtension, oldExtension));
        var host = new FakeHost { TrayReady = false };
        using var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);
        Assert.Single(host.PageBindings);
        Assert.Empty(host.TrayBindings);
        Assert.True(host.AddTrayCalls >= 2, "旧实例应处于托盘待办状态");

        var newExtension = new FakeExtension("新实例", [Page("route", "新页")], [Tray("new-cmd", "新命令")]);
        source.Set(new AvaloniaContributionOffer(Package, newExtension, newExtension));
        host.TrayReady = true;
        coordinator.SynchronizeForTests();

        var page = Assert.Single(host.PageBindings);
        Assert.Same(newExtension.Pages[0], page.Contribution);
        var tray = Assert.Single(host.TrayBindings);
        Assert.Equal("new-cmd", tray.Id);
        Assert.Equal("新命令", tray.Title);
        Assert.DoesNotContain(host.Operations, operation => operation.Contains("old-cmd", StringComparison.Ordinal));

        var callsAfterReplacement = host.AddTrayCalls;
        coordinator.SynchronizeForTests();
        Assert.Equal(callsAfterReplacement, host.AddTrayCalls);
        Assert.Single(host.TrayBindings);
    }

    [Fact]
    public void StoppedOldInstance_IsReclaimedAfterContributionsRemovedAndReferencesReleased()
    {
        var weak = MountThenStopAndRelease();
        for (var pass = 0; pass < 4 && weak.IsAlive; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(weak.IsAlive, "协调器清除 attached/pending 后不应再钉住已停止的插件实例");
        GC.KeepAlive(weak);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountThenStopAndRelease()
    {
        var source = new FakeSource();
        var extension = new FakeExtension("可回收旧实例", [Page("route", "页面")], [Tray("cmd", "命令")]);
        source.Set(new AvaloniaContributionOffer(Package, extension, extension));
        var host = new FakeHost();
        var coordinator = new AvaloniaExtensionCoordinator(host, source, NullLogger.Instance);
        Assert.Single(host.PageBindings);
        Assert.Single(host.TrayBindings);
        source.Set();
        coordinator.SynchronizeForTests();
        Assert.Empty(host.PageBindings);
        Assert.Empty(host.TrayBindings);
        coordinator.Dispose();
        return new WeakReference(extension);
    }

    private static AvaloniaPageContribution Page(string tag, string title) =>
        new(tag, title, "Document", () => new Border());

    private static AvaloniaTrayCommand Tray(string id, string title) => new(id, title, _ => Task.CompletedTask);

    private sealed class FakeExtension : IExusiAIPlugin, IAvaloniaExtension
    {
        public FakeExtension(string name, IReadOnlyList<AvaloniaPageContribution> pages, IReadOnlyList<AvaloniaTrayCommand> tray)
        {
            Name = name;
            Pages = pages;
            Tray = tray;
        }

        public string Name { get; }
        public IReadOnlyList<AvaloniaPageContribution> Pages { get; }
        public IReadOnlyList<AvaloniaTrayCommand> Tray { get; }
        public Action? OnGetPages { get; set; }
        public bool ThrowGettingTray { get; set; }
        public Task InitializeAsync(IExtensionContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IReadOnlyList<AvaloniaPageContribution> GetPages()
        {
            OnGetPages?.Invoke();
            return Pages;
        }
        public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() =>
            ThrowGettingTray ? throw new IOException("模拟托盘贡献获取瞬时失败") : Tray;
    }

    private sealed class FakeSource : IAvaloniaContributionSource
    {
        private AvaloniaContributionOffer[] running = [];
        private EventHandler? changed;
        public int SubscribeCount { get; private set; }
        public int UnsubscribeCount { get; private set; }
        public event EventHandler? Changed
        {
            add { changed += value; SubscribeCount++; }
            remove { changed -= value; UnsubscribeCount++; }
        }
        public void Set(params AvaloniaContributionOffer[] offers) => running = offers;
        public IReadOnlyList<AvaloniaContributionOffer> SnapshotRunning() => running;
    }

    private sealed record PageBinding(string PackageId, AvaloniaPageContribution Contribution);
    private sealed record TrayBinding(string PackageId, string Id, string Title);

    private sealed class FakeHost : IAvaloniaContributionHost
    {
        private readonly List<PageBinding> pages = [];
        private readonly List<TrayBinding> trays = [];
        public IReadOnlyList<PageBinding> PageBindings => pages;
        public IReadOnlyList<TrayBinding> TrayBindings => trays;
        public List<string> Operations { get; } = [];
        public string? RejectTag { get; set; }
        public string? ThrowOnRemovePagesForPackage { get; set; }
        public bool TrayReady { get; set; } = true;
        public int AddTrayCalls { get; private set; }
        public int AddPageCalls { get; private set; }

        public bool AddPluginPage(string packageId, AvaloniaPageContribution contribution)
        {
            AddPageCalls++;
            Operations.Add("page+:" + packageId + ":" + contribution.Tag);
            if (contribution.Tag == RejectTag || pages.Any(page => string.Equals(page.Contribution.Tag, contribution.Tag, StringComparison.OrdinalIgnoreCase)))
                return false;
            pages.Add(new(packageId, contribution));
            return true;
        }

        public bool AddPluginTrayCommands(string packageId, IReadOnlyList<AvaloniaTrayCommand> commands)
        {
            AddTrayCalls++;
            Operations.Add("trays+:" + packageId);
            if (!TrayReady) return false;
            if (trays.Any(binding => binding.PackageId == packageId)) return commands.Count == 0;
            foreach (var command in commands)
            {
                Operations.Add("tray+:" + packageId + ":" + command.Id);
                trays.Add(new(packageId, command.Id, command.Title));
            }
            return true;
        }

        public void RemovePluginPages(string packageId)
        {
            Operations.Add("pages-:" + packageId);
            if (ThrowOnRemovePagesForPackage == packageId) throw new InvalidOperationException("模拟移除页面异常");
            pages.RemoveAll(binding => binding.PackageId == packageId);
        }

        public void RemovePluginTrayCommands(string packageId)
        {
            Operations.Add("trays-:" + packageId);
            trays.RemoveAll(binding => binding.PackageId == packageId);
        }
    }
}
