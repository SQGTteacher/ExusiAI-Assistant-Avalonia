using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Plugin;
using ClassIsland.Core.Models.XamlTheme;
using ClassIsland.Services;
using ClassIsland.Shared.ComponentModels;
using ClassIsland.Shared.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.ClassIsland.Tests;

public sealed class XamlThemeServiceSafetyTests
{
    private const string SharedRootName = "theme-tx-shared";
    private static string Root => Path.Combine(AppContext.BaseDirectory, SharedRootName);
    private static string ConfigDirectory => Path.Combine(Root, "Config");
    private static string EnabledThemesFile => Path.Combine(ConfigDirectory, "EnabledThemes.json");

    [AvaloniaFact]
    public async Task SafeModeToggleOnlySavesPreferenceAndNeverAttachesStyles()
    {
        var previousSafe = global::ClassIsland.App.ApplicationCommand.Safe;
        var previousDirectory = Environment.CurrentDirectory;
        var previousIntegrated = IXamlThemeService.IntegratedThemes.ToList();
        try
        {
            global::ClassIsland.App.ApplicationCommand.Safe = true;
            PrepareRoot(["classisland.fluent", "theme.valid"]);
            InstallIntegratedThemes();
            Environment.CurrentDirectory = Root;

            var service = CreateService(out var window, out var border);
            var baselineBytes = File.ReadAllBytes(EnabledThemesFile);

            var result = await service.SetThemeEnabledAsync("theme.valid2", true);

            Assert.Equal(XamlThemeChangeStatus.PreferenceSaved, result.Status);
            Assert.False(result.Succeeded);
            Assert.Contains("未应用", result.Message);
            Assert.Contains("安全模式", result.Message);
            Assert.Equal(["classisland.fluent", "theme.valid", "theme.valid2"], service.EnabledThemes);
            Assert.Equal(["classisland.fluent", "theme.valid", "theme.valid2"], ReadSavedEnabledThemes());
            Assert.NotEqual(baselineBytes, File.ReadAllBytes(EnabledThemesFile));
            Assert.Empty(GetRootStyles(service));
            Assert.Empty(border.Styles);
            Assert.Equal(0, service.ActualVerticalSafeAreaPx);
            service.Dispose();
        }
        finally
        {
            global::ClassIsland.App.ApplicationCommand.Safe = previousSafe;
            RestoreIntegratedThemes(previousIntegrated);
            Environment.CurrentDirectory = previousDirectory;
            TryDeleteRoot();
        }
    }

    [AvaloniaFact]
    public async Task UnavailableHostOnlySavesPreferenceUntilHostIsAttachedAgain()
    {
        var previousSafe = global::ClassIsland.App.ApplicationCommand.Safe;
        var previousDirectory = Environment.CurrentDirectory;
        var previousIntegrated = IXamlThemeService.IntegratedThemes.ToList();
        try
        {
            global::ClassIsland.App.ApplicationCommand.Safe = false;
            PrepareRoot(["classisland.fluent", "theme.valid"]);
            InstallIntegratedThemes();
            Environment.CurrentDirectory = Root;

            var service = new XamlThemeService(
                NullLogger<XamlThemeService>.Instance,
                new FakePluginMarketService(),
                null!,
                null!);
            var result = await service.SetThemeEnabledAsync("theme.valid2", true);

            Assert.Equal(XamlThemeChangeStatus.PreferenceSaved, result.Status);
            Assert.False(result.Succeeded);
            Assert.Contains("宿主", result.Message);
            Assert.Equal(["classisland.fluent", "theme.valid", "theme.valid2"], service.EnabledThemes);
            Assert.Equal(["classisland.fluent", "theme.valid", "theme.valid2"], ReadSavedEnabledThemes());
            Assert.Empty(GetRootStyles(service));

            var window = new Window();
            var border = new Border();
            service.SetStylesHostForTests(border, window);
            service.LoadAllThemes();
            Assert.Contains<IStyle>(GetRootStyles(service), border.Styles);
            Assert.True(service.Themes.Single(x => x.Manifest.Id == "theme.valid2").IsLoaded);

            var disableResult = await service.SetThemeEnabledAsync("theme.valid2", false);
            Assert.Equal(XamlThemeChangeStatus.Applied, disableResult.Status);
            Assert.Equal(["classisland.fluent", "theme.valid"], service.EnabledThemes);
            Assert.Equal(["classisland.fluent", "theme.valid"], ReadSavedEnabledThemes());
            service.Dispose();
        }
        finally
        {
            global::ClassIsland.App.ApplicationCommand.Safe = previousSafe;
            RestoreIntegratedThemes(previousIntegrated);
            Environment.CurrentDirectory = previousDirectory;
            TryDeleteRoot();
        }
    }

    [AvaloniaFact]
    public async Task WriteFailureRestoresOriginalStylesListAndConfigBytes()
    {
        var previousSafe = global::ClassIsland.App.ApplicationCommand.Safe;
        var previousDirectory = Environment.CurrentDirectory;
        var previousIntegrated = IXamlThemeService.IntegratedThemes.ToList();
        try
        {
            global::ClassIsland.App.ApplicationCommand.Safe = false;
            PrepareRoot(["classisland.fluent", "theme.valid"]);
            InstallIntegratedThemes();
            Environment.CurrentDirectory = Root;

            var service = CreateService(out _, out var border);
            service.LoadAllThemes();
            var baselineStyles = GetRootStyles(service);
            var baselineCount = baselineStyles.Count;
            var baselineSafeArea = service.ActualVerticalSafeAreaPx;
            var baselineBytes = File.ReadAllBytes(EnabledThemesFile);
            Assert.Contains<IStyle>(baselineStyles, border.Styles);

            AtomicFileWriter.FaultInjector = (stage, path) =>
            {
                if (stage == AtomicWriteStage.BeforeReplace &&
                    path.EndsWith("EnabledThemes.json", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("注入的 EnabledThemes 替换失败");
            };

            var result = await service.SetThemeEnabledAsync("theme.valid2", true);

            Assert.Equal(XamlThemeChangeStatus.RolledBack, result.Status);
            Assert.False(result.Succeeded);
            Assert.Contains("已恢复原来的主题设置", result.Message);
            Assert.Equal(["classisland.fluent", "theme.valid"], service.EnabledThemes);
            Assert.Equal(baselineBytes, File.ReadAllBytes(EnabledThemesFile));
            Assert.Same(baselineStyles, GetRootStyles(service));
            Assert.Contains<IStyle>(baselineStyles, border.Styles);
            Assert.Equal(baselineCount, GetRootStyles(service).Count);
            Assert.Equal(baselineSafeArea, service.ActualVerticalSafeAreaPx);
            Assert.False(service.Themes.Single(x => x.Manifest.Id == "theme.valid2").IsLoaded);
            Assert.Empty(Directory.EnumerateFiles(ConfigDirectory, "EnabledThemes.json*.tmp"));

            AtomicFileWriter.FaultInjector = null;
            var retry = await service.SetThemeEnabledAsync("theme.valid2", true);
            Assert.Equal(XamlThemeChangeStatus.Applied, retry.Status);
            Assert.Equal(["classisland.fluent", "theme.valid", "theme.valid2"], ReadSavedEnabledThemes());
            Assert.Contains<IStyle>(GetRootStyles(service), border.Styles);
            service.Dispose();
        }
        finally
        {
            AtomicFileWriter.FaultInjector = null;
            global::ClassIsland.App.ApplicationCommand.Safe = previousSafe;
            RestoreIntegratedThemes(previousIntegrated);
            Environment.CurrentDirectory = previousDirectory;
            TryDeleteRoot();
        }
    }

    [AvaloniaFact]
    public async Task DisposedServiceRejectsToggleWithoutWriting()
    {
        var previousSafe = global::ClassIsland.App.ApplicationCommand.Safe;
        var previousDirectory = Environment.CurrentDirectory;
        var previousIntegrated = IXamlThemeService.IntegratedThemes.ToList();
        try
        {
            global::ClassIsland.App.ApplicationCommand.Safe = false;
            PrepareRoot(["classisland.fluent", "theme.valid"]);
            InstallIntegratedThemes();
            Environment.CurrentDirectory = Root;

            var service = CreateService(out _, out _);
            service.LoadAllThemes();
            var baselineBytes = File.ReadAllBytes(EnabledThemesFile);
            service.Dispose();

            var result = await service.SetThemeEnabledAsync("theme.valid2", true);

            Assert.Equal(XamlThemeChangeStatus.Rejected, result.Status);
            Assert.False(result.Succeeded);
            Assert.Equal(["classisland.fluent", "theme.valid"], service.EnabledThemes);
            Assert.Equal(baselineBytes, File.ReadAllBytes(EnabledThemesFile));
        }
        finally
        {
            global::ClassIsland.App.ApplicationCommand.Safe = previousSafe;
            RestoreIntegratedThemes(previousIntegrated);
            Environment.CurrentDirectory = previousDirectory;
            TryDeleteRoot();
        }
    }

    private static XamlThemeService CreateService(out Window window, out Border border)
    {
        var service = new XamlThemeService(
            NullLogger<XamlThemeService>.Instance,
            new FakePluginMarketService(),
            null!,
            null!);
        window = new Window();
        border = new Border();
        service.SetStylesHostForTests(border, window);
        return service;
    }

    private static void PrepareRoot(string[] enabled)
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, true);
        Directory.CreateDirectory(Path.Combine(ConfigDirectory, "Themes"));
        Directory.CreateDirectory(Path.Combine(Root, "Cache"));
        File.WriteAllText(EnabledThemesFile, JsonSerializer.Serialize(enabled));
    }

    private static void TryDeleteRoot()
    {
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void InstallIntegratedThemes()
    {
        // 外部主题夹具：不依赖测试输出未复制的 Avalonia.Markup.Xaml.Loader 运行时程序集。
        IXamlThemeService.IntegratedThemes.Clear();
        var themesDirectory = Path.Combine(ConfigDirectory, "Themes");
        WriteThemeFixture(themesDirectory, "classisland.fluent", "测试 Fluent", 20);
        WriteThemeFixture(themesDirectory, "theme.valid", "有效主题", 5);
        WriteThemeFixture(themesDirectory, "theme.valid2", "可启用的有效主题", 5);
    }

    private static void WriteThemeFixture(string themesDirectory, string id, string name, double safeAreaPx)
    {
        var directory = Path.Combine(themesDirectory, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "manifest.yml"),
            $"id: {id}\nname: {name}\nauthor: ExusiAI tests\nversion: 1.0.0\ndescription: test fixture\nbanner: banner.png\nverticalSafeAreaPx: {safeAreaPx}\n");
        File.WriteAllText(Path.Combine(directory, "Styles.axaml"), """
            <Styles xmlns="https://github.com/avaloniaui">
                <Style Selector="TextBlock">
                    <Setter Property="Opacity" Value="0.9" />
                </Style>
            </Styles>
            """);
    }


    private static void RestoreIntegratedThemes(List<ThemeInfo> previous)
    {
        IXamlThemeService.IntegratedThemes.Clear();
        foreach (var theme in previous)
            IXamlThemeService.IntegratedThemes.Add(theme);
    }

    private static string[] ReadSavedEnabledThemes()
    {
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(EnabledThemesFile))
            ?? throw new InvalidOperationException("EnabledThemes.json 反序列化为空。");
    }

    private static Styles GetRootStyles(XamlThemeService service)
    {
        var property = typeof(XamlThemeService).GetProperty("RootStyles", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("找不到属性 RootStyles。");
        return (Styles)(property.GetValue(service) ?? throw new InvalidOperationException("RootStyles 为空。"));
    }

    private sealed class FakePluginMarketService : IPluginMarketService
    {
        public ObservableDictionary<string, PluginInfo> MergedPlugins { get; } = [];

        public bool IsLoadingPluginSource { get; set; }

        public double PluginSourceDownloadProgress { get; set; }

        public Exception? Exception { get; set; }

        public ObservableDictionary<string, PluginIndex> Indexes { get; } = [];

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? RestartRequested
        {
            add { }
            remove { }
        }

        public Task RefreshPluginSourceAsync() => Task.CompletedTask;

        public void RequestDownloadPlugin(string id)
        {
        }

        public PluginIndexItem? ResolveMarketPlugin(string id) => null;

        public void LoadPluginSource()
        {
        }

        public IEnumerable<PluginIndexInfo> GetIndexInfos() => [];

        public void UpdateAllPlugins(bool discardDisabled = false)
        {
        }
    }
}