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
using ClassIsland.Shared.Helpers;
using ClassIsland.Shared.ComponentModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.ClassIsland.Tests;

public sealed class XamlThemeServiceIntegrationTests
{
    private const string ValidStyles = """
        <Styles xmlns="https://github.com/avaloniaui">
            <Style Selector="TextBlock">
                <Setter Property="Opacity" Value="0.9" />
            </Style>
        </Styles>
        """;

    private const string CorruptStyles = """
        <Styles xmlns="https://github.com/avaloniaui">
            <Style Selector="TextBlock">
                <Setter Property="Opacity" Value="0.9">
            </Style>
        </Styles>
        """;

    [AvaloniaFact]
    public async Task CorruptThemeEnableRestoresOriginalListStylesAndConfigFile()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var previousIntegrated = IXamlThemeService.IntegratedThemes.ToList();
        // 固定测试根：XamlThemeService 的静态路径在首次类型初始化时绑定到当前目录，
        // 顺序执行的多个主题测试必须共用同一根目录（每个测试前后自行清理）。
        var root = Path.Combine(AppContext.BaseDirectory, "theme-tx-shared");
        if (Directory.Exists(root))
            Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        try
        {
            Environment.CurrentDirectory = root;
            var configDirectory = Path.Combine(root, "Config");
            var themesDirectory = Path.Combine(configDirectory, "Themes");
            Directory.CreateDirectory(themesDirectory);
            Directory.CreateDirectory(Path.Combine(root, "Cache"));

            var originalEnabled = new[] { "classisland.fluent", "theme.valid" };
            var enabledThemesFile = Path.Combine(configDirectory, "EnabledThemes.json");
            File.WriteAllText(enabledThemesFile, JsonSerializer.Serialize(originalEnabled));

            IXamlThemeService.IntegratedThemes.Clear();
            // 使用外部主题夹具，避免测试输出依赖 Avalonia.Markup.Xaml.Loader 运行时程序集；
            // 生产环境的编译期资源主题仍由 AvaloniaXamlLoader.Load 加载。
            CreateThemeDirectory(Path.Combine(themesDirectory, "classisland.fluent"), "classisland.fluent", "测试 Fluent", ValidStyles, 20);
            CreateThemeDirectory(Path.Combine(themesDirectory, "theme.valid"), "theme.valid", "有效主题", ValidStyles, 5);
            CreateThemeDirectory(Path.Combine(themesDirectory, "theme.valid2"), "theme.valid2", "可启用的有效主题", ValidStyles, 5);
            CreateThemeDirectory(Path.Combine(themesDirectory, "theme.corrupt"), "theme.corrupt", "损坏主题", CorruptStyles, 5);
            var service = new XamlThemeService(
                NullLogger<XamlThemeService>.Instance,
                new FakePluginMarketService(),
                null!,
                null!);
            service.SetStylesHostForTests(new Border(), new Window());

            service.LoadAllThemes();
            Assert.Equal(originalEnabled, service.EnabledThemes);
            var fluentTheme = service.Themes.Single(x => x.Manifest.Id == "classisland.fluent");
            var validTheme = service.Themes.Single(x => x.Manifest.Id == "theme.valid");
            Assert.True(fluentTheme.IsLoaded, fluentTheme.Error?.ToString());
            Assert.True(validTheme.IsLoaded, validTheme.Error?.ToString());
            Assert.All(service.Themes, theme => Assert.False(theme.IsError, theme.Error?.ToString()));
            var baselineStyles = GetRootStyles(service);
            var baselineStyleCount = baselineStyles.Count;
            var baselineSafeArea = service.ActualVerticalSafeAreaPx;
            Assert.True(baselineStyleCount > 0);
            Assert.Equal(20, baselineSafeArea);

            var result = await service.SetThemeEnabledAsync("theme.corrupt", true);

            Assert.Equal(XamlThemeChangeStatus.RolledBack, result.Status);
            Assert.False(result.Succeeded);
            Assert.Contains("主题“损坏主题”加载失败：", result.Message);
            Assert.Contains("已恢复原来的主题设置", result.Message);
            Assert.Equal(originalEnabled, service.EnabledThemes);
            Assert.Equal(originalEnabled, ReadSavedEnabledThemes(enabledThemesFile));
            Assert.True(service.Themes.Single(x => x.Manifest.Id == "classisland.fluent").IsLoaded);
            Assert.True(service.Themes.Single(x => x.Manifest.Id == "theme.valid").IsLoaded);
            Assert.False(service.Themes.Single(x => x.Manifest.Id == "theme.corrupt").IsLoaded);
            Assert.Equal(baselineStyleCount, GetRootStyles(service).Count);
            Assert.Equal(baselineSafeArea, service.ActualVerticalSafeAreaPx);

            var noChangeResult = await service.SetThemeEnabledAsync("theme.corrupt", false);
            Assert.Equal(XamlThemeChangeStatus.NoChange, noChangeResult.Status);
            Assert.Equal(originalEnabled, ReadSavedEnabledThemes(enabledThemesFile));

            var enabledResult = await service.SetThemeEnabledAsync("theme.valid2", true);
            Assert.Equal(XamlThemeChangeStatus.Applied, enabledResult.Status);
            Assert.True(enabledResult.Succeeded);
            var expectedWithValid2 = new[] { "classisland.fluent", "theme.valid", "theme.valid2" };
            Assert.Equal(expectedWithValid2, service.EnabledThemes);
            Assert.Equal(expectedWithValid2, ReadSavedEnabledThemes(enabledThemesFile));
            Assert.True(service.Themes.Single(x => x.Manifest.Id == "theme.valid2").IsLoaded);
            service.Dispose();
        }
        finally
        {
            IXamlThemeService.IntegratedThemes.Clear();
            foreach (var theme in previousIntegrated)
                IXamlThemeService.IntegratedThemes.Add(theme);
            Environment.CurrentDirectory = previousDirectory;
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void CreateThemeDirectory(string directory, string id, string name, string styles, double safeAreaPx = 5)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "manifest.yml"),
            $"id: {id}\nname: {name}\nauthor: ExusiAI tests\nversion: 1.0.0\ndescription: test fixture\nbanner: banner.png\nverticalSafeAreaPx: {safeAreaPx}\n");
        File.WriteAllText(Path.Combine(directory, "Styles.axaml"), styles);
    }

    private static string[] ReadSavedEnabledThemes(string path)
    {
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("EnabledThemes.json 反序列化为空。");
    }

    private static Styles GetRootStyles(XamlThemeService service)
    {
        return GetProperty<Styles>(service, "RootStyles");
    }

    private static T GetProperty<T>(object target, string propertyName)
    {
        var property = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"找不到属性 {propertyName}。");
        return (T)(property.GetValue(target) ?? throw new InvalidOperationException($"属性 {propertyName} 为空。"));
    }

    private static void SetProperty(object target, string propertyName, object value)
    {
        var property = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"找不到属性 {propertyName}。");
        property.SetValue(target, value);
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