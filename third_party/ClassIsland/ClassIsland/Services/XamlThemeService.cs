using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Helpers;
using ClassIsland.Core.Models;
using ClassIsland.Core.Models.Plugin;
using ClassIsland.Core.Models.XamlTheme;
using ClassIsland.Shared;
using ClassIsland.Shared.ComponentModels;
using ClassIsland.Shared.Helpers;
using CommunityToolkit.Mvvm.ComponentModel;
using Downloader;
using Microsoft.Extensions.Logging;
using Sentry;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ClassIsland.Services;

public class XamlThemeService : ObservableRecipient, IXamlThemeService, IDisposable
{
    private static readonly FieldInfo? s_stylesAppliedField = typeof(StyledElement).GetField("_stylesApplied", BindingFlags.Instance | BindingFlags.NonPublic);
    
    public ILogger<XamlThemeService> Logger { get; }
    public IPluginMarketService PluginMarketService { get; }
    public SettingsService SettingsService { get; }
    private IComponentsService ComponentsService { get; }
    private Styles RootStyles { get; set; } = [];
    private readonly SemaphoreSlim _themeEnableGate = new(1, 1);
    private bool _suppressEnabledThemesAutoSave;
    private bool _persistenceFault;
    private bool _isDisposed;
    private Window? _resolvedWindow;
    private Border? _attachedBorder;
    private Window? _attachedWindow;
    private bool _stylesAttached;

    public Window? MainWindow { get; set; }
    
    private Border? ResourceLoaderBorder { get; set; }

    public static readonly string ThemesPath = Path.Combine(CommonDirectories.AppConfigPath, "Themes");
    public static readonly string EnabledThemesPath = Path.Combine(CommonDirectories.AppConfigPath, "EnabledThemes.json");
    public static readonly string ThemesPkgRootPath = Path.Combine(CommonDirectories.AppCacheFolderPath, "ThemePackages");

    public ObservableCollection<ThemeInfo> Themes { get; } = [];

    public ObservableDictionary<string, ThemeInfo> MergedThemes
    {
        get => _mergedThemes;
        set => SetProperty(ref _mergedThemes, value);
    }

    public ObservableDictionary<string, ThemeIndex> Indexes { get; } = [];

    public ObservableDictionary<string, DownloadProgress> DownloadTasks { get; } = new();

    public ObservableCollection<string> EnabledThemes { get; }

    
    private ObservableDictionary<string, ThemeInfo> _mergedThemes = [];

    public event EventHandler? RestartRequested;

    public double ActualVerticalSafeAreaPx { get; set; } = 0.0;


    public XamlThemeService(ILogger<XamlThemeService> logger, IPluginMarketService pluginMarketService,
        SettingsService settingsService, IComponentsService componentsService)
    {
        Logger = logger;
        PluginMarketService = pluginMarketService;
        SettingsService = settingsService;
        ComponentsService = componentsService;
        EnabledThemes = ConfigureFileHelper.LoadConfig<ObservableCollection<string>>(EnabledThemesPath);
        if (EnabledThemes.Count == 0)
        {
            EnabledThemes.Add("classisland.fluent");
        }
        EnabledThemes.CollectionChanged += EnabledThemesOnCollectionChanged;
        if (App.ApplicationCommand.Safe)
        {
            return;
        }
        
        ProcessThemeInstall();
        // LoadAllThemes();
        //LoadThemeSource();
    }

    /// <summary>由窗体在初始化后调用；只缓存当前窗口真正拥有的资源宿主。</summary>
    private Border? ResolveStylesHost(Window? window)
    {
        if (window is null)
            return null;
        if (ResourceLoaderBorder is not null && ReferenceEquals(_resolvedWindow, window))
            return ResourceLoaderBorder;
        Border? border = null;
        try
        {
            border = window.FindControl<Border>("ResourceLoaderBorder");
        }
        catch (Exception exception)
        {
            Logger?.LogWarning(exception, "无法在当前主窗口中查找主题资源宿主");
        }
        if (border is not null)
        {
            ResourceLoaderBorder = border;
            _resolvedWindow = window;
        }
        return border;
    }

    /// <summary>测试用：把一个 Border 绑定为指定窗口的主题资源宿主，不触碰真实窗口或用户数据。</summary>
    internal void SetStylesHostForTests(Border border, Window window)
    {
        ResourceLoaderBorder = border;
        _resolvedWindow = window;
        MainWindow = window;
    }

    public void LoadAllThemes()
    {
        LoadThemeSource();

        if (App.ApplicationCommand.Safe || _isDisposed)
        {
            _stylesAttached = false;
            return;
        }
        var window = MainWindow;
        var border = ResolveStylesHost(window);
        if (window is null || border is null)
        {
            _stylesAttached = false;
            Logger?.LogWarning("主窗口尚未提供 ResourceLoaderBorder，主题样式不会在挂载前被标记为已应用。");
            return;
        }

        var build = BuildThemeStyles(EnabledThemes.ToArray());
        try
        {
            SwapStyles(border, window, build.Styles);
        }
        catch (Exception exception)
        {
            _stylesAttached = false;
            Logger?.LogError(exception, "无法挂载主题样式");
            return;
        }
        ApplyThemeStates(build);
        ActualVerticalSafeAreaPx = build.SafeArea;
    }

    /// <summary>
    /// 在 UI 线程上串行执行一次主题启用状态变更。只有全部候选主题离树构建成功并挂到当前资源宿主后
    /// 才保存启用列表；加载失败不写盘，写盘失败恢复原列表和原 Styles 对象。安全模式或宿主不可用时
    /// 只保存偏好并报告 PreferenceSaved，绝不报告 Applied。
    /// </summary>
    public async Task<XamlThemeChangeResult> SetThemeEnabledAsync(string themeId, bool isEnabled)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("只能在 UI 线程上切换 XAML 主题。");
        if (_isDisposed)
            return new XamlThemeChangeResult(XamlThemeChangeStatus.Rejected, "主题服务已停止，无法更改主题。");
        if (!await _themeEnableGate.WaitAsync(0))
            return new XamlThemeChangeResult(XamlThemeChangeStatus.Busy, "正在应用主题更改，请稍候。");

        try
        {
            if (_isDisposed)
                return new XamlThemeChangeResult(XamlThemeChangeStatus.Rejected, "主题服务已停止，无法更改主题。");
            var originalThemeIds = EnabledThemes.ToArray();
            var displayName = Themes.FirstOrDefault(x => x.Manifest.Id == themeId)?.Manifest.Name;
            if (string.IsNullOrWhiteSpace(displayName) && MergedThemes.TryGetValue(themeId, out var mergedTheme))
                displayName = mergedTheme.Manifest.Name;

            var previousStyles = RootStyles;
            var previousBorder = _attachedBorder;
            var previousWindow = _attachedWindow;
            var previousAttached = _stylesAttached;
            var previousSafeArea = ActualVerticalSafeAreaPx;
            var previousStates = Themes.Select(theme => new ThemeStateSnapshot(theme, theme.IsLoaded, theme.IsError, theme.Error)).ToArray();

            XamlThemeApplyOutcome RestoreOriginal()
            {
                try
                {
                    if (previousAttached)
                    {
                        if (_isDisposed || previousBorder is null || previousWindow is null ||
                            !ReferenceEquals(previousWindow, MainWindow))
                            return XamlThemeApplyOutcome.Failure("主题资源宿主已失效，无法恢复原样式。");
                        SwapStyles(previousBorder, previousWindow, previousStyles);
                    }
                    else
                    {
                        var currentBorder = _attachedBorder;
                        if (currentBorder is not null && !ReferenceEquals(RootStyles, previousStyles) &&
                            currentBorder.Styles.Contains(RootStyles))
                            currentBorder.Styles.Remove(RootStyles);
                        RootStyles = previousStyles;
                        _stylesAttached = false;
                        _attachedBorder = null;
                        _attachedWindow = null;
                        if (currentBorder is not null)
                            s_stylesAppliedField?.SetValue(currentBorder, false);
                    }
                    ActualVerticalSafeAreaPx = previousSafeArea;
                    foreach (var snapshot in previousStates)
                    {
                        snapshot.Theme.IsLoaded = snapshot.IsLoaded;
                        snapshot.Theme.IsError = snapshot.IsError;
                        snapshot.Theme.Error = snapshot.Error;
                    }
                    return XamlThemeApplyOutcome.Success();
                }
                catch (Exception exception)
                {
                    return XamlThemeApplyOutcome.Failure("恢复原主题样式失败：" + XamlThemeEnableTransaction.DescribeException(exception), exception);
                }
            }

            var deferredReason = (string?)null;
            if (App.ApplicationCommand.Safe)
                deferredReason = "当前为安全模式，不会加载或应用主题样式；请在正常启动后再切换。";
            else if (MainWindow is null || ResolveStylesHost(MainWindow) is null)
                deferredReason = "主题资源宿主当前不可用，未改动当前样式；正常启动后生效。";

            _suppressEnabledThemesAutoSave = true;
            try
            {
                var result = XamlThemeEnableTransaction.Execute(
                    originalThemeIds,
                    themeId,
                    isEnabled,
                    string.IsNullOrWhiteSpace(displayName) ? themeId : displayName,
                    ReplaceEnabledThemes,
                    ApplyThemesToHost,
                    PersistEnabledThemes,
                    RestoreOriginal,
                    deferredReason);

                if (result.Status is XamlThemeChangeStatus.Applied or XamlThemeChangeStatus.FallbackApplied
                    or XamlThemeChangeStatus.PreferenceSaved)
                    _persistenceFault = false;
                else if (result.Status == XamlThemeChangeStatus.Failed)
                    _persistenceFault = true;
                return result;
            }
            finally
            {
                _suppressEnabledThemesAutoSave = false;
            }
        }
        finally
        {
            _themeEnableGate.Release();
        }
    }

    private XamlThemeApplyOutcome ApplyThemesToHost(IReadOnlyList<string> themeIds)
    {
        if (_isDisposed)
            return XamlThemeApplyOutcome.Failure("主题服务已停止，未应用样式。");
        if (App.ApplicationCommand.Safe)
            return XamlThemeApplyOutcome.Failure("安全模式下禁止应用主题样式。");
        var window = MainWindow;
        var border = ResolveStylesHost(window);
        if (window is null || border is null)
            return XamlThemeApplyOutcome.Failure("主题资源宿主当前不可用，未应用样式。");

        ThemeBuildResult build;
        try
        {
            build = BuildThemeStyles(themeIds);
        }
        catch (Exception exception)
        {
            return XamlThemeApplyOutcome.Failure(XamlThemeEnableTransaction.DescribeException(exception), exception);
        }
        if (build.Errors.Count > 0)
        {
            var first = build.Errors.Values.First();
            return XamlThemeApplyOutcome.Failure(build.ErrorMessage, first.Exception);
        }

        try
        {
            SwapStyles(border, window, build.Styles);
        }
        catch (Exception exception)
        {
            return XamlThemeApplyOutcome.Failure("无法挂载主题样式：" + XamlThemeEnableTransaction.DescribeException(exception), exception);
        }
        ApplyThemeStates(build);
        ActualVerticalSafeAreaPx = build.SafeArea;
        return XamlThemeApplyOutcome.Success();
    }

    private void PersistEnabledThemes(IReadOnlyList<string> themeIds)
    {
        ConfigureFileHelper.SaveConfig(EnabledThemesPath, themeIds.ToArray());
        _persistenceFault = false;
    }

    private void EnabledThemesOnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_suppressEnabledThemesAutoSave || _isDisposed)
            return;
        if (_persistenceFault)
        {
            Logger?.LogWarning("主题配置上次保存失败，已暂停自动保存，避免覆盖最后可读的 EnabledThemes.json。");
            return;
        }
        try
        {
            PersistEnabledThemes(EnabledThemes.ToArray());
        }
        catch (Exception exception)
        {
            _persistenceFault = true;
            Logger?.LogError(exception, "保存主题启用列表失败，已暂停后续自动保存");
        }
    }

    private void ReplaceEnabledThemes(IReadOnlyList<string> themeIds)
    {
        EnabledThemes.Clear();
        foreach (var themeId in themeIds)
            EnabledThemes.Add(themeId);
    }

    private sealed class ThemeBuildIssue
    {
        public ThemeBuildIssue(string themeId, string message, Exception? exception)
        {
            ThemeId = themeId;
            Message = message;
            Exception = exception;
        }

        public string ThemeId { get; }
        public string Message { get; }
        public Exception? Exception { get; }
    }

    private sealed class ThemeBuildResult
    {
        public Styles Styles { get; } = [];
        public double SafeArea { get; set; }
        public HashSet<string> LoadedIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ThemeBuildIssue> Errors { get; } = new(StringComparer.Ordinal);

        public string ErrorMessage => string.Join("；", Errors.Values.Select(issue => issue.Message).Distinct());
    }

    private sealed class ThemeStateSnapshot
    {
        public ThemeStateSnapshot(ThemeInfo theme, bool isLoaded, bool isError, Exception? error)
        {
            Theme = theme;
            IsLoaded = isLoaded;
            IsError = isError;
            Error = error;
        }

        public ThemeInfo Theme { get; }
        public bool IsLoaded { get; }
        public bool IsError { get; }
        public Exception? Error { get; }
    }

    /// <summary>离树构建候选样式；不修改 RootStyles、Border 或 ThemeInfo 的可见状态。</summary>
    private ThemeBuildResult BuildThemeStyles(IReadOnlyList<string> themeIds)
    {
        var result = new ThemeBuildResult();
        foreach (var id in themeIds)
        {
            if (result.Errors.ContainsKey(id))
                continue;
            var theme = Themes.FirstOrDefault(x => x.Manifest.Id == id);
            if (theme is null)
            {
                result.Errors[id] = new ThemeBuildIssue(id, $"找不到已启用的主题“{id}”，无法加载它的样式", null);
                continue;
            }
            try
            {
                result.Styles.Add(LoadThemeStyle(theme));
                result.LoadedIds.Add(id);
                result.SafeArea = Math.Max(theme.Manifest.VerticalSafeAreaPx, result.SafeArea);
            }
            catch (Exception exception)
            {
                var name = string.IsNullOrWhiteSpace(theme.Manifest.Name) ? id : theme.Manifest.Name;
                result.Errors[id] = new ThemeBuildIssue(
                    id,
                    $"主题“{name}”加载失败：{XamlThemeEnableTransaction.DescribeException(exception)}",
                    exception);
                Logger?.LogError(exception, "无法加载主题样式 {}", id);
            }
        }
        return result;
    }

    private IStyle LoadThemeStyle(ThemeInfo themeInfo)
    {
        if (themeInfo.IsExternal)
        {
            var themePath = Path.Combine(themeInfo.Path, "Styles.axaml");
            Logger.LogInformation("正在从文件加载主题 {}", themePath);
            var uri = new Uri(Path.GetFullPath(themePath));
            if (AvaloniaRuntimeXamlLoader.Load(File.ReadAllText(themePath), Assembly.GetExecutingAssembly(), uri: uri) is
                not Styles styles)
            {
                throw new InvalidOperationException($"主题样式文件 {themePath} 的根元素不是 Styles。");
            }
            return styles;
        }

        var themeUri = themeInfo.ThemeUri ?? throw new InvalidOperationException("资源主题必须指定主题 Uri");
        Logger.LogInformation("正在从资源加载主题 {}", themeUri);
        return (IStyle)AvaloniaXamlLoader.Load(themeUri);
    }

    private void SwapStyles(Border border, Window window, Styles styles)
    {
        var previous = RootStyles;
        var hadPrevious = ReferenceEquals(previous, styles) || border.Styles.Contains(previous);
        if (!ReferenceEquals(previous, styles) && border.Styles.Contains(previous))
            border.Styles.Remove(previous);
        try
        {
            if (!border.Styles.Contains(styles))
                border.Styles.Add(styles);
        }
        catch
        {
            try
            {
                if (border.Styles.Contains(styles))
                    border.Styles.Remove(styles);
                if (!ReferenceEquals(previous, styles) && hadPrevious && !border.Styles.Contains(previous))
                    border.Styles.Add(previous);
                s_stylesAppliedField?.SetValue(border, false);
            }
            catch
            {
                // 原始挂载异常优先向上抛出，由事务走原样式/ Fluent 恢复。
            }
            throw;
        }

        s_stylesAppliedField?.SetValue(border, false);
        RootStyles = styles;
        _stylesAttached = true;
        _attachedBorder = border;
        _attachedWindow = window;
    }

    private void ApplyThemeStates(ThemeBuildResult build)
    {
        foreach (var theme in Themes)
        {
            var id = theme.Manifest.Id;
            build.Errors.TryGetValue(id, out var issue);
            theme.IsLoaded = issue is null && build.LoadedIds.Contains(id);
            theme.IsError = issue is not null;
            theme.Error = issue?.Exception;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        EnabledThemes.CollectionChanged -= EnabledThemesOnCollectionChanged;
        _stylesAttached = false;
        _attachedBorder = null;
        _attachedWindow = null;
        ResourceLoaderBorder = null;
        _resolvedWindow = null;
        MainWindow = null;
        GC.SuppressFinalize(this);
    }


    public void LoadThemeSource()
    {
        Logger.LogInformation("正在加载主题源");
        LoadLocalThemes();
        PluginMarketService.LoadPluginSource();
        var merged = new ObservableDictionary<string, ThemeInfo>();
        Indexes.Clear();
        
        foreach (var themeLocal in Themes)
        {
            var id = themeLocal.Manifest.Id;
            merged[id] = themeLocal;
        }


        var indexInfos = PluginMarketService.GetIndexInfos().ToList();
        foreach (var i in indexInfos)
        {
            var indexFolderPath = Path.Combine(Services.PluginService.PluginsIndexPath, i.Id);
            var name = Path.GetFileName(indexFolderPath);
            Logger.LogDebug("正在加载主题源：{}", name);
            var indexPath = Path.Combine(indexFolderPath, "themes.json");
            if (!File.Exists(indexPath))
                continue;
            var index = Indexes[name] = ConfigureFileHelper.LoadConfig<ThemeIndex>(indexPath);
            var pluginIndex = PluginMarketService.Indexes.GetValueOrDefault(name) ?? new PluginIndex()
            {
                DownloadMirrors = Services.PluginMarketService.FallbackMirrors
            };
            var mirror = i.SelectedMirror;
            if (!pluginIndex.DownloadMirrors.TryGetValue(mirror, out var root))
            {
                root = pluginIndex.DownloadMirrors.First().Value;
            }
            Logger.LogDebug("主题源 {} 选择的镜像根：{}", name, root);
            foreach (var theme in index.Themes)
            {
                var id = theme.Manifest.Id;
                theme.DownloadUrl = theme.DownloadUrl.Replace("{root}", root);
                if (merged.ContainsKey(id) && merged[id].IsLocal)
                {
                    var themeLocal = merged[id];
                    themeLocal.IsAvailableOnMarket = true;
                    themeLocal.DownloadCount = theme.DownloadCount;
                    themeLocal.StarsCount = theme.StarsCount;
                    if (Version.TryParse(themeLocal.Manifest.Version, out var versionLocal) &&
                        Version.TryParse(theme.Manifest.Version, out var versionRemote) &&
                        versionRemote > versionLocal)
                    {
                        themeLocal.IsUpdateAvailable = true;
                    }

                    merged.Remove(id);
                    merged[id] = themeLocal;
                    continue;
                }
                theme.IsAvailableOnMarket = true;
                theme.RealBannerPath = theme.RealBannerPath.Replace("{root}", root);
                merged[id] = theme;
            }
        }

        MergedThemes = merged;
        BindDownloadTasks();
    }

    private void BindDownloadTasks()
    {
        foreach (var i in DownloadTasks)
        {
            var b = MergedThemes.TryGetValue(i.Key, out var v);
            if (!b || v == null)
                continue;
            v.DownloadProgress = i.Value;
        }

        foreach (var theme in MergedThemes.Where(theme => File.Exists(Path.Combine(ThemesPkgRootPath, theme.Value.Manifest.Id + ".zip"))))
        {
            theme.Value.RestartRequired = true;
        }
    }

    private void LoadLocalThemes()
    {
        Themes.Clear();
        foreach (var integratedTheme in IXamlThemeService.IntegratedThemes)
        {
            Themes.Add(integratedTheme);
        }
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        foreach (var i in Directory.GetDirectories(ThemesPath))
        {
            var manifest = new ThemeManifest()
            {
                Name = Path.GetFileName(i),
                Id = Path.GetFileName(i),
            };
            var themeInfo = new ThemeInfo
            {
                Path = Path.GetFullPath(i)
            };
            try
            {
                if (File.Exists(Path.Combine(i, "manifest.yml")))
                {
                    var yaml = File.ReadAllText(Path.Combine(i, "manifest.yml"));
                    manifest = deserializer.Deserialize<ThemeManifest>(yaml);
                }

                themeInfo.Manifest = manifest;
                themeInfo.Path = Path.GetFullPath(i);
                themeInfo.IsLocal = true;
                themeInfo.RealBannerPath = Path.GetFullPath(Path.Combine(themeInfo.Path, themeInfo.Manifest.Banner));
            }
            catch (Exception e)
            {
                themeInfo.IsError = true;
                themeInfo.Error = e;
                Logger.LogError(e, "无法加载主题元数据 {}", i);
            }
            Themes.Add(themeInfo);
        }
    }

    public async void RequestDownloadTheme(string id)
    {
        var item = Indexes.Select(i => i.Value.Themes
                .FirstOrDefault(x => x.Manifest.Id == id))
            .OfType<ThemeIndexItem>()
            .FirstOrDefault();
        var transaction = SentrySdk.StartTransaction("Download Theme", "theme.download");
        transaction.SetTag("theme.id", id);

        if (item == null)
        {
            Logger.LogWarning("找不到符合id的主题：{}", id);
            transaction.Finish(SpanStatus.NotFound);
            return;
        }
        transaction.SetTag("theme", item.Manifest.Name);

        if (DownloadTasks.ContainsKey(id))
        {
            Logger.LogWarning("{}已正在下载。", id);
            transaction.Finish(SpanStatus.AlreadyExists);
            return;
        }

        Logger.LogInformation("开始下载主题：{}", id);
        var spanDownload = transaction.StartChild("download");
        var url = item.DownloadUrl;
        var md5 = item.DownloadMd5;
        var task = new DownloadProgress()
        {
            IsDownloading = true
        };
        DownloadTasks[id] = task;
        var archive = Path.GetTempFileName() + ".tmp";
        var download = DownloadBuilder.New()
            .WithUrl(url)
            .WithFileLocation(archive)
            .WithConfiguration(new DownloadConfiguration())
            .Build();
        transaction.SetTag("url", url);
        if (Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var uri))
        {
            transaction.SetTag("url.host", uri.Host);
        }

        var stopwatch = new Stopwatch();
        var destFileName = Path.Combine(ThemesPkgRootPath, id + ".zip");
        download.DownloadFileCompleted += (sender, args) =>
        {
            stopwatch.Stop();
            transaction.SetExtra("download.size", download.TotalFileSize);
            var speed = stopwatch.Elapsed.TotalSeconds == 0
                ? 0.0
                : download.TotalFileSize / stopwatch.Elapsed.TotalSeconds;
            transaction.SetExtra("download.bytesPerSecond", speed);
            if (args.Error != null)
            {
                spanDownload.Finish(args.Error, SpanStatus.InternalError);
                throw new Exception($"无法下载主题 {id}：{args.Error.Message}", args.Error);
            }
            spanDownload.Finish(SpanStatus.Ok);

            var spanValidateChecksum = transaction.StartChild("validate");
            ChecksumHelper.VerifyChecksum(archive, md5);
            spanValidateChecksum.Finish(SpanStatus.Ok);

            var spanMoveToCache = transaction.StartChild("moveToCache");
            File.Move(archive, destFileName, true);
            spanMoveToCache.Finish(SpanStatus.Ok);
        };
        download.DownloadProgressChanged += (sender, args) =>
        {
            task.Progress = args.ProgressPercentage;
        };
        try
        {
            BindDownloadTasks();
            stopwatch.Start();
            await download.StartAsync(task.CancellationToken);
            if (!Themes.Any(x => x.Manifest.Id == id && EnabledThemes.Contains(id)))
            {
                InstallTheme(destFileName);
                LoadThemeSource();
            }
            else
            {
                if (MergedThemes.TryGetValue(id, out var plugin))
                {
                    plugin.RestartRequired = true;
                }
                item.RestartRequired = true;
                RestartRequested?.Invoke(this, EventArgs.Empty);
            }
            Logger.LogInformation("主题 {} 下载完成。", id);
            transaction.Finish(SpanStatus.Ok);
        }
        catch (Exception e)
        {
            task.Exception = e;
            transaction.GetLastActiveSpan()?.Finish(e, SpanStatus.InternalError);
            transaction.Finish(e, SpanStatus.InternalError);
            Logger.LogError(e, "无法从 {} 下载主题 {}", url, id);
        }
        task.IsDownloading = false;
        DownloadTasks.Remove(id);
    }

    private void ProcessThemeInstall()
    {
        if (!Directory.Exists(ThemesPkgRootPath))
        {
            Directory.CreateDirectory(ThemesPkgRootPath);
        }
        if (!Directory.Exists(ThemesPath))
        {
            Directory.CreateDirectory(ThemesPath);
        }

        foreach (var pkgPath in Directory.EnumerateFiles(ThemesPkgRootPath).Where(x => Path.GetExtension(x) == ".zip"))
        {
            try
            {
                InstallTheme(pkgPath);
            }
            catch (Exception e)
            {
                Logger.LogError(e, "无法安装主题 {}", pkgPath);
            }
        }

        foreach (var pkg in Directory.EnumerateDirectories(ThemesPath).Where(x => Path.Exists(Path.Combine(x, ".uninstall"))))
        {
            try
            {
                Directory.Delete(pkg, true);
            }
            catch (Exception e)
            {
                Logger.LogError(e, "无法卸载主题 {}", pkg);
            }
        }
    }

    private static void InstallTheme(string pkgPath)
    {
        var deserializer = new DeserializerBuilder()
            .IgnoreUnmatchedProperties()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();

        using (var pkg = ZipFile.OpenRead(pkgPath))
        {
            var mf = pkg.GetEntry("manifest.yml");
            if (mf == null)
                return;
            var mfText = new StreamReader(mf.Open()).ReadToEnd();
            var manifest = deserializer.Deserialize<PluginManifest>(mfText);
            var targetPath = Path.Combine(ThemesPath, manifest.Id);
            if (Directory.Exists(targetPath))
            {
                Directory.Delete(targetPath, true);
            }

            Directory.CreateDirectory(targetPath);
            ZipFile.ExtractToDirectory(pkgPath, targetPath);
        }
        File.Delete(pkgPath);
    }

    public async Task PackageThemeAsync(string id, string outputPath)
    {
        var plugin = Themes.FirstOrDefault(x => x.Manifest.Id == id);
        if (plugin == null)
        {
            throw new ArgumentException($"找不到主题 {id}。", nameof(id));
        }

        await Task.Run(() =>
        {
            if (File.Exists(outputPath))
                File.Delete(outputPath);
            ZipFile.CreateFromDirectory(plugin.Path, outputPath);
        });
    }
}
