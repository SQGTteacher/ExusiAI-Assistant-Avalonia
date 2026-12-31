using ClassIsland.Core.Controls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Enums.SettingsWindow;
using ClassIsland.Core.Services.Registry;
using ClassIsland.Shared;
using ClassIsland.Shared.Enums;
using ClassIsland.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ClassIsland.Services;
using Sentry;
using System.IO;
using ClassIsland.Controls;
using Path = System.IO.Path;
using System.Web;
using ClassIsland.Core.Enums;
using ClassIsland.Core.Models.SettingsWindow;
using ClassIsland.Helpers;
using System.Transactions;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Data.Core;
using Avalonia.Interactivity;
using Avalonia.Labs.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassIsland.Core.Helpers.UI;
using ClassIsland.Core.Models.UI;
using ClassIsland.Platforms.Abstraction;
using DynamicData;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Data;
using FluentAvalonia.UI.Navigation;
using FluentAvalonia.UI.Windowing;
using Markdown.Avalonia.Full;
using ReactiveUI;
using WindowsShortcutFactory;
using Control = Avalonia.Controls.Control;
using SaveFileDialog = Avalonia.Controls.SaveFileDialog;
using TaskDialog = FluentAvalonia.UI.Controls.TaskDialog;
using TaskDialogButton = FluentAvalonia.UI.Controls.TaskDialogButton;

namespace ClassIsland.Views;

/// <summary>
/// SettingsWindowNew.xaml 的交互逻辑
/// </summary>
public partial class SettingsWindowNew : MyWindow, INavigationPageFactory
{
    private const string KeepHistoryParameterName = "ci_keepHistory";
    private const string ErrorPageId = "_error";

    public SettingsNewViewModel ViewModel { get; } = new();

    private bool IsOpened { get; set; } = false;

    public IManagementService ManagementService { get; }

    private IHangService HangService { get; }

    private ILogger<SettingsWindowNew> Logger;

    private DiagnosticService DiagnosticService { get; }

    public SettingsService SettingsService { get; }

    public static readonly string StartupSettingsPage = "general";

    private IComponentsService ComponentsService { get; }
    private ITutorialService TutorialService { get; }

    private string LaunchSettingsPage { get; set; } = StartupSettingsPage;

    private bool _isFirstNavigated = false;

    private readonly Dictionary<string, SettingsPageBase?> _cachedPages = new();

    private readonly SettingsAccessGate _settingsAccessGate;
    private long _settingsAccessIntent;
    private long _settingsContentEpoch;
    private long _activeNavigationContentEpoch = -1;
    
    public static readonly FuncValueConverter<object?, double> ControlToWidthConverter = new(x =>
    {
        if (x is Control control)
        {
            return control.Margin.Left + control.Width + control.Margin.Right;
        }

        return 0;
    });

    public SettingsWindowNew(IManagementService managementService, IHangService hangService,
        ILogger<SettingsWindowNew> logger, DiagnosticService diagnosticService, SettingsService settingsService,
        IComponentsService componentsService, IUriNavigationService uriNavigationService,
        ITutorialService tutorialService)
    {
        Logger = logger;
        DataContext = this;
        ManagementService = managementService;
        _settingsAccessGate = new SettingsAccessGate(CreateSettingsAuthorizationContext,
            ManagementService.AuthorizeByLevel, Logger);
        if (ManagementService is global::ClassIsland.Services.Management.ManagementService liveManagement)
        {
            liveManagement.AuthorizationConfigChanged += OnManagementAuthorizationConfigChanged;
        }
        ComponentsService = componentsService;
        TutorialService = tutorialService;
        DiagnosticService = diagnosticService;
        HangService = hangService;
        SettingsService = settingsService;
        SettingsService.Settings.PropertyChanged += SettingsOnPropertyChanged;
        InitializeComponent();
        // SplashScreen = new EmptySplashScreen();

        TitleBar.ExtendsContentIntoTitleBar = true;
        TitleBar.TitleBarHitTestType = TitleBarHitTestType.Complex;
        NavigationFrame.NavigationPageFactory = this;
        ViewModel.PropertyChanged += ViewModelOnPropertyChanged;

        if (ManagementService.Policy.DisableSettingsEditing)
        {
            LaunchSettingsPage = "about";
        }

        BuildNavigationMenuItems();
        SettingsService.Settings
            .ObservableForProperty(x => x.IsDebugOptionsEnabled)
            .Subscribe(_ => BuildNavigationMenuItems());

        TitleBar.Height = 48;
        if (OperatingSystem.IsMacOS())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.PreferSystemChrome;
            ExtendClientAreaTitleBarHeightHint = -1;
            SystemDecorations = SystemDecorations.Full;
        }
    }

    private void BuildNavigationMenuItems()
    {
        NavigationView.MenuItems.Clear();
        ViewModel.FlattenNavigationItemsCache.Clear();

        var infosBase = SettingsWindowRegistryService.Registered
            .Where(x => !x.HideDefault)
            .Where(x => !(ManagementService.Policy.DisableSettingsEditing && x.Category == SettingsPageCategory.Internal))
            .Where(x => !(ManagementService.Policy.DisableSettingsEditing && x.Category == SettingsPageCategory.External))
            .Where(x => !(ManagementService.Policy.DisableSettingsEditing && x.Category == SettingsPageCategory.External))
            .Where(x => !(ManagementService.Policy.DisableDebugMenu && x.Category == SettingsPageCategory.Debug))
            .Where(x => !(!SettingsService.Settings.IsDebugOptionsEnabled && x.Category == SettingsPageCategory.Debug))
            .OrderBy(x => x.Category)
            .ToList();
        var infos = infosBase
            .GroupBy(x => x.Category)
            .ToList();
        var groups = infosBase
            .GroupBy(x => x.GroupId)
            .ToList();
        var addedGroups = new HashSet<string>();
        foreach (var info in infos)
        {
            foreach (var i in info)
            {
                if (i.GroupId != null && (addedGroups.Contains(i.GroupId)))
                {
                    continue;
                }

                NavigationViewItem item;

                if (i.GroupId != null && SettingsWindowRegistryService.Groups.TryGetValue(i.GroupId, out var group))
                {
                    
                    item = new NavigationViewItem()
                    {
                        IconSource = group.IconSource,
                        Content = group.Name,
                        Tag = i,
                        // IsExpanded = true
                    };

                    if (groups.FirstOrDefault(x => x.Key == i.GroupId) is {} groupItems)
                    {
                        List<NavigationViewItem> children =
                        [
                            ..groupItems.Select(x => new NavigationViewItem()
                            {
                                IconSource = new FluentIconSource(x.UnSelectedIconGlyph),
                                Content = x.Name,
                                Tag = x
                            })
                        ];
                        ViewModel.FlattenNavigationItemsCache.AddRange(children);
                        item.MenuItems.AddRange(children);
                    }

                    addedGroups.Add(i.GroupId);
                }
                else
                {
                    item = new NavigationViewItem()
                    {
                        IconSource = new FluentIconSource(i.UnSelectedIconGlyph),
                        Content = i.Name,
                        Tag = i
                    };
                    ViewModel.FlattenNavigationItemsCache.Add(item);
                }
                
                NavigationView.MenuItems.Add(item);
                
            }
            
            if (info == infos.Last())
            {
                continue;
            }
            
            NavigationView.MenuItems.Add(new NavigationViewItemSeparator());
        }
    }

    private async void ViewModelOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ViewModel.SelectedPageInfo)) return;
        if (!IsLoaded || !ViewModel.IsRendered)
            return;
        await CoreNavigate(ViewModel.SelectedPageInfo);
    }

    private void SettingsOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_isFirstNavigated && ViewModel.SelectedPageInfo is not null)
        {
            return;
        }
        var page = SettingsWindowRegistryService.Registered.FirstOrDefault(x => x.Id == LaunchSettingsPage);
        ViewModel.IsRendered = true;
        await CoreNavigate(page);
        ViewModel.IsCoverVisible = false;
        _isFirstNavigated = true;
        // await CoreNavigate(ViewModel.SelectedPageInfo);
    }

    private async void NavigationServiceOnNavigating(object sender, NavigatingCancelEventArgs e)
    {
        ViewModel.IsNavigating = true;
    }

    private async Task UpdateEchoCaveAsync()
    {
        if (ViewModel.EchoCaveTextsAll.Count <= 0)
        {
            var stream = AssetLoader.Open(new Uri("avares://ClassIsland/Assets/Tellings.txt"));

            var sayings = await new StreamReader(stream).ReadToEndAsync();
            ViewModel.EchoCaveTextsAll = [..sayings.Split(Environment.NewLine)];
        }
        if (ViewModel.EchoCaveTexts.Count <= 0)
        {
            var collection = ViewModel.EchoCaveTextsAll.ToList();
            var countRaw = collection.Count;
            for (var i = 0; i < countRaw; i++)
            {
                var randomIndex = Random.Shared.Next(0, collection.Count - 1);
                ViewModel.EchoCaveTexts.Add(collection[randomIndex]);
                collection.RemoveAt(randomIndex);
            }
        }
        //Console.WriteLine(ViewModel.SayingsCollection.Count);
        if (ViewModel.EchoCaveTexts.Count > 0)
        {
            ViewModel.CurrentEchoCaveText = ViewModel.EchoCaveTexts[0];
            ViewModel.EchoCaveTexts.RemoveAt(0);
        }
    }

    private async void NavigationServiceOnLoadCompleted(object sender, NavigationEventArgs e)
    {
        if (e.Parameter is SettingsWindowNavigationData { IsNavigateFromSettingsWindow: true } data)
        {
            var transaction = data.Transaction as ITransactionTracer;
            var span = data.Span as ISpan;
            try
            {
                // 如果是从设置导航栏导航的，并且没有要求保留历史记录，那么就要清除掉返回项目
                if (!data.KeepHistory)
                {
                    NavigationFrame.BackStack.Clear();
                }

                ViewModel.IsNavigating = false;
                span?.Finish(SpanStatus.Ok);
                transaction?.Finish(SpanStatus.Ok);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "无法完成设置页面导航 {}", ViewModel.SelectedPageInfo?.Id);
                span?.Finish(ex, SpanStatus.InternalError);
                transaction?.Finish(SpanStatus.InternalError);
            }
        }
        else if (e.NavigationMode == NavigationMode.Back)
        {
            // 对于通过其它方式导航的设置页面，需要手动设置选中的导航菜单项
            var info = e.Content is SettingsPageBase spb
                ? SettingsWindowRegistryService.Registered.FirstOrDefault(x => Equals(x.Id, spb.Tag))
                : null;
            if (info != null)
            {
                SelectNavigationItem(info);
            }
            ViewModel.SelectedPageInfo = info;
        }
        ViewModel.IsNavigating = false;
        ViewModel.CanGoBack = NavigationFrame.CanGoBack;
    }


    private async void NavigationListBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private async Task CoreNavigate(SettingsPageInfo? info, Uri? uri = null, bool trackIntent = true)
    {
        Logger.LogTrace("pre-开始导航");
        if (info == null)
        {
            return;
        }
        var intent = trackIntent ? BeginSettingsAccessIntent() : Volatile.Read(ref _settingsAccessIntent);
        if (!await _settingsAccessGate.EnsureAuthorizedAsync() || !IsCurrentSettingsAccessIntent(intent))
        {
            return;
        }
        if (Equals(info, ViewModel.SelectedPageInfo))
        {
            return;
        }

        var transaction = SentrySdk.StartTransaction("Navigate SettingsPage", "settings.navigate");
        transaction.SetTag("navigationPage", info.Name);
        transaction.SetTag("navigationPage.id", info.Id);
        var spanLoadPhase1 = transaction.StartChild("setupPage");
        switch (info.Category)
        {
            // 判断是否可以导航
            case SettingsPageCategory.Internal or SettingsPageCategory.External when
                ManagementService.Policy.DisableSettingsEditing:
            case SettingsPageCategory.Debug when
                ManagementService.Policy.DisableDebugMenu:
                return;
        }

        if (ViewModel.IsNavigating)
        {
            // 旧行为占位：仍无条件拒绝；只有撤权代次变化后才可识别并回收失效忙态。
            if (!CanStartNavigationWhileBusy(Volatile.Read(ref _settingsContentEpoch), Volatile.Read(ref _activeNavigationContentEpoch)))
                return;
            ViewModel.IsNavigating = false;
        }
        Logger.LogTrace("开始导航");
        ViewModel.FrameContent = null;
        ViewModel.IsPopupOpen = false;
        ViewModel.IsNavigating = true;
        var navigationContentEpoch = Volatile.Read(ref _settingsContentEpoch);
        Volatile.Write(ref _activeNavigationContentEpoch, navigationContentEpoch);
        try
        {
            SelectNavigationItem(info);

            ViewModel.SelectedPageInfo = info;

            var uriQuery = HttpUtility.ParseQueryString(uri?.Query ?? "");
            var keepHistory = uriQuery[KeepHistoryParameterName] == "true";
            if (SettingsService.Settings.ShowEchoCaveWhenSettingsPageLoading)
            {
                await UpdateEchoCaveAsync();
                if (!CanResumeAuthorizedNavigation(navigationContentEpoch, Volatile.Read(ref _settingsContentEpoch)))
                {
                    if (ShouldReleaseNavigationBusy(navigationContentEpoch, Volatile.Read(ref _activeNavigationContentEpoch)))
                        ViewModel.IsNavigating = false;
                    return;
                }
            }
            
            HangService.AssumeHang();
            // 清空抽屉
            ViewModel.IsDrawerOpen = false;
            ViewModel.DrawerContent = null;
            // 进行导航
            if (!keepHistory)
            {
                NavigationFrame.BackStack.Clear();
            }
            var spanLoadPhase2 = transaction.StartChild("frameNavigate");
            var data = new SettingsWindowNavigationData(true, uri != null, uri, keepHistory, transaction, spanLoadPhase2, info);
            NavigationFrame.NavigateFromObject(data);
            //ViewModel.FrameContent;
            if (!keepHistory)
            {
                NavigationFrame.BackStack.Clear();
            }
            spanLoadPhase1.Finish(SpanStatus.Ok);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法完成设置页面导航 {}", info.Id);
            spanLoadPhase1.Finish(ex, SpanStatus.InternalError);
            transaction.Finish(SpanStatus.InternalError);
            if (ShouldClearNavigationBusyAfterFailure(navigationContentEpoch, Volatile.Read(ref _activeNavigationContentEpoch)))
                ViewModel.IsNavigating = false;
            if (!CanResumeAuthorizedNavigation(navigationContentEpoch, Volatile.Read(ref _settingsContentEpoch)))
            {
                if (ShouldReleaseNavigationBusy(navigationContentEpoch, Volatile.Read(ref _activeNavigationContentEpoch)))
                    ViewModel.IsNavigating = false;
                return;
            }
            if (info.Id != ErrorPageId)
            {
                await CoreNavigate(SettingsWindowRegistryService.Registered.First(x => x.Id == ErrorPageId),
                    new Uri("classisland://app/settings/_error?error=true"));
            }
        }
        //finally
        //{
        //    ViewModel.IsNavigating = false;
        //}
    }

    private SettingsPageBase? GetPage(string? id, out bool cached)
    {
        cached = false;
        if (_cachedPages.TryGetValue(id ?? "", out var page))
        {
            cached = true;
            return page;
        }
        var pageNew = IAppHost.Host?.Services.GetKeyedService<SettingsPageBase>(id);
        if (SettingsService.Settings.SettingsPagesCachePolicy >= 1)
        {
            _cachedPages[id ?? ""] = pageNew;
        }

        if (pageNew != null)
        {
            pageNew.Tag = id;
        }
        return pageNew;
    }

    private void SettingsWindowNew_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ViewModel.IsViewCompressed = Width < 800;
        if (WindowState == WindowState.Maximized)
            ViewModel.IsViewCompressed = false;
        if (!ViewModel.IsViewCompressed)
        {
            ViewModel.IsNavigationDrawerOpened = true;
        }
    }

    private void ButtonBaseToggleNavigationDrawer_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsNavigationDrawerOpened = !ViewModel.IsNavigationDrawerOpened;
    }

    private void ButtonGoBack_OnClick(object sender, RoutedEventArgs e)
    {
        NavigationFrame.GoBack();
    }

    /// <summary>
    /// 由嵌入宿主在设置内容移入宿主页时设置。此时独立窗口只剩占位内容，
    /// 导航请求必须转交宿主，不能在空白窗口上 Show()；为 null 时保持上游独立行为。
    /// </summary>
    /// <summary>授权判断只使用不可逆摘要作为内存指纹；凭据原文不写日志、不进入指纹字段。</summary>
    private SettingsAuthorizationContext CreateSettingsAuthorizationContext()
    {
        var policy = ManagementService.Policy;
        var credential = ManagementService.CredentialConfig;
        var credentialDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            (credential.UserCredential ?? string.Empty) + "\u001f" + (credential.AdminCredential ?? string.Empty))));
        var policyState = policy is null ? string.Empty : string.Join(",",
            policy.DisableProfileClassPlanEditing, policy.DisableProfileTimeLayoutEditing,
            policy.DisableProfileSubjectsEditing, policy.DisableProfileEditing,
            policy.DisableSettingsEditing, policy.DisableSplashCustomize,
            policy.DisableDebugMenu, policy.AllowExitManagement, policy.DisableEasterEggs);
        var raw = string.Join("\u001f", ManagementService.IsManagementEnabled, policyState,
            (int)credential.EditSettingsAuthorizeLevel, credentialDigest);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return new SettingsAuthorizationContext(policy?.DisableSettingsEditing == true,
            credential.EditSettingsAuthorizeLevel, fingerprint);
    }

    private void OnManagementAuthorizationConfigChanged(object? sender, EventArgs e)
    {
        // 策略变化也属于一次新的失效意图；不能在旧页面的迟到回调里撤掉随后重新验证的新授权。
        InvalidateSettingsAuthorization();
    }

    /// <summary>供嵌入宿主在本页离开、会话停止/重建时调用，使旧授权与延迟导航一起失效。</summary>
    public void InvalidateSettingsAuthorization()
    {
        Interlocked.Increment(ref _settingsContentEpoch);
        var intent = Interlocked.Increment(ref _settingsAccessIntent);
        _settingsAccessGate.Invalidate();
        void RevokeIfStillCurrent()
        {
            if (!IsCurrentSettingsAccessIntent(intent)) return;
            _settingsAccessGate.Invalidate();
            ClearAuthorizedContent();
        }
        if (Dispatcher.UIThread.CheckAccess())
            RevokeIfStillCurrent();
        else
            Dispatcher.UIThread.Post(RevokeIfStillCurrent);
    }

    /// <summary>立即撤下可编辑页/抽屉/弹框；重新进入时必须再次经过统一授权。</summary>
    public void RevokeSettingsAuthorization()
    {
        Interlocked.Increment(ref _settingsContentEpoch);
        Interlocked.Increment(ref _settingsAccessIntent);
        _settingsAccessGate.Invalidate();
        ClearAuthorizedContent();
    }

    private void ClearAuthorizedContent()
    {
        ViewModel.IsNavigating = false;
        ViewModel.IsDrawerOpen = false;
        ViewModel.DrawerContent = null;
        ViewModel.IsPopupOpen = false;
        ViewModel.IsRequestedRestart = false;
        ViewModel.SelectedPageInfo = null;
        ViewModel.FrameContent = new TextBlock
        {
            Text = "设置编辑授权已失效或管理策略已变化。请重新进入此页并完成管理员验证。",
            Margin = new global::Avalonia.Thickness(28),
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
        };
        NavigationFrame.BackStack.Clear();
        NavigationFrame.Content = ViewModel.FrameContent;
    }

    // 等待挂起期间若发生隐藏/离开/撤权/重建，旧调整不能再挂页、清历史或进入错误页回退。
    internal static bool CanResumeAuthorizedNavigation(long capturedContentEpoch, long currentContentEpoch)
        => capturedContentEpoch == currentContentEpoch;

    // 旧导航被撤权后若仍持有活动忙态，必须释放；若已有新导航接管忙态，旧续作不能清掉它。
    internal static bool ShouldReleaseNavigationBusy(long capturedContentEpoch, long activeContentEpoch)
        => capturedContentEpoch == activeContentEpoch;

    // 异常收尾只能清除自己仍持有的忙态；新导航接管后，旧失败不得清掉新忙态。
    internal static bool ShouldClearNavigationBusyAfterFailure(long capturedContentEpoch, long activeContentEpoch) => capturedContentEpoch == activeContentEpoch;

    // 同代忙态仍拒绝重入；只有已被撤权换代且旧收尾被跳过/尚未释放的忙态可由新导航回收。
    internal static bool CanStartNavigationWhileBusy(long currentContentEpoch, long activeContentEpoch)
        => currentContentEpoch != activeContentEpoch;

    private long BeginSettingsAccessIntent() => Interlocked.Increment(ref _settingsAccessIntent);

    private bool IsCurrentSettingsAccessIntent(long intent) => intent == Volatile.Read(ref _settingsAccessIntent);

    /// <summary>嵌入宿主直接挂载前必须调用的同一个可等待授权入口。</summary>
    public Task<bool> EnsureSettingsAuthorizedAsync() => EnsureSettingsAuthorizedAsync(CancellationToken.None);

    /// <summary>宿主可取消自己的授权等待；共享凭据验证不随此令牌取消，仍由授权门按代次决定是否授予。</summary>
    public async Task<bool> EnsureSettingsAuthorizedAsync(CancellationToken cancellationToken)
    {
        // 重新进入/重新验证就是新的挂载意图；此前隐藏动作投递的撤权回调不能清掉这次新内容。
        var intent = BeginSettingsAccessIntent();
        return await _settingsAccessGate.EnsureAuthorizedAsync(cancellationToken).ConfigureAwait(true)
               && IsCurrentSettingsAccessIntent(intent);
    }

    private SettingsAccessGate SettingsAccessGateForThisWindow => _settingsAccessGate;

    public Func<string?, Uri?, Task>? EmbeddedNavigationHandler { get; set; }

    /// <summary>嵌入宿主的主窗口，用于把设置弹窗挂到可见的宿主窗口上。</summary>
    public TopLevel? EmbeddedHostTopLevel { get; set; }

    // 独立运行时仍是原来的 this（Window 重载）；嵌入时才是宿主窗口。
    private Window DialogWindow => EmbeddedHostTopLevel as Window ?? this;

    public async void Open()
    {
        try
        {
            await OpenAuthorizedAsync(null, null);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法打开设置窗口。");
        }
    }

    public async void Open(string key, Uri? uri = null)
    {
        try
        {
            await OpenAuthorizedAsync(key, uri);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法打开设置页 {Key}。", key);
        }
    }

    private async Task OpenAuthorizedAsync(string? key, Uri? uri)
    {
        var intent = BeginSettingsAccessIntent();
        if (!await _settingsAccessGate.EnsureAuthorizedAsync() || !IsCurrentSettingsAccessIntent(intent))
        {
            return;
        }

        if (EmbeddedNavigationHandler is not null)
        {
            if (key is not null)
            {
                LaunchSettingsPage = key;
            }
            await EmbeddedNavigationHandler(key, uri);
            return;
        }

        var page = key is null
            ? null
            : SettingsWindowRegistryService.Registered.FirstOrDefault(x => x.Id == key) ?? ViewModel.SelectedPageInfo;
        if (key is not null && page is not null)
        {
            LaunchSettingsPage = key;
            await CoreNavigate(page, uri, trackIntent: false);
            if (!IsCurrentSettingsAccessIntent(intent))
            {
                return;
            }
        }

        if (!IsOpened)
        {
            SentrySdk.Metrics.EmitCounter("views.SettingsWindow.open", 1);
            IsOpened = true;
            Show();
        }
        else
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();
            if (ViewModel.SelectedPageInfo is null)
            {
                var restore = SettingsWindowRegistryService.Registered.FirstOrDefault(x => x.Id == LaunchSettingsPage);
                await CoreNavigate(restore, null, trackIntent: false);
            }
        }
        TutorialService.PushToNextSentence("classisland.getStarted.welcome/systems");
    }

    /// <summary>
    /// 供嵌入宿主直接切换设置页，不打开独立窗口。
    /// </summary>
    public Task NavigateTo(SettingsPageInfo? info, Uri? uri = null) => CoreNavigate(info, uri);

    /// <summary>所有菜单特权命令共用的重新授权检查；关闭/拒绝不改变原可见状态。</summary>
    private async Task<bool> EnsureCommandAuthorizedAsync()
    {
        try
        {
            var intent = BeginSettingsAccessIntent();
            return await _settingsAccessGate.EnsureAuthorizedAsync() && IsCurrentSettingsAccessIntent(intent);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "设置命令授权检查失败。");
            return false;
        }
    }

    public async void OpenUri(Uri uri)
    {
        try
        {
            if (uri.Segments.Length > 2)
            {
                var uriSegment = uri.Segments[2].EndsWith('/') ? uri.Segments[2][..^1] : uri.Segments[2];
                await OpenAuthorizedAsync(uriSegment, uri);
            }
            else if (uri.Segments.Length == 2)
            {
                await OpenAuthorizedAsync(null, null);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法打开 ClassIsland 设置 URI {Uri}。", uri);
        }
    }

    private void SettingsWindowNew_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            return;
        }
        e.Cancel = true;
        IsOpened = false;
        // 独立窗口每次关闭都撤下旧授权与已授权内容；再次打开必须重新验证，不能复用上一位用户的授权。
        RevokeSettingsAuthorization();
        Hide();
        SettingsService.SaveSettings("关闭应用设置窗口");
        ComponentsService.SaveConfig();
        App.GetService<IAutomationService>().SaveConfig("关闭应用设置窗口");
        if (SettingsService.Settings.SettingsPagesCachePolicy <= 1)
        {
            _cachedPages.Clear();
        }
        GC.Collect();
    }

    private void CommandBindingOpenDrawer_OnExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        RequestOpenDrawer(e.Parameter);
    }

    /// <summary>供独立窗口命令和嵌入宿主的转接绑定共用的授权抽屉入口。</summary>
    public void RequestOpenDrawer(object? content)
    {
        _ = OpenDrawerAuthorizedAsync(() => content);
    }

    private async Task OpenDrawerAuthorizedAsync(Func<object?> contentProvider)
    {
        try
        {
            var intent = BeginSettingsAccessIntent();
            if (!await _settingsAccessGate.EnsureAuthorizedAsync() || !IsCurrentSettingsAccessIntent(intent))
            {
                return;
            }
            var content = contentProvider();
            if (!IsCurrentSettingsAccessIntent(intent))
            {
                return;
            }
            ViewModel.DrawerContent = content;
            ViewModel.IsDrawerOpen = true;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法打开设置抽屉。");
        }
    }

    private void CommandBindingCloseDrawer_OnExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        ViewModel.IsDrawerOpen = false;
    }

    private void ButtonRestartApp_OnClick(object sender, RoutedEventArgs e)
    {
        RequestRestart();
    }
    bool IsShowingRestartDialog = false;

    // 确认框可跨撤权/新挂载存活。主按钮只对发起本次确认的同一意图与仍有效的授权快照生效，不能借用之后的新授权。
    internal static bool CanApplyConfirmedRestart(bool primaryConfirmed, long capturedIntent, long currentIntent, bool authorizationStillValid)
        => primaryConfirmed && capturedIntent == currentIntent && authorizationStillValid;

    private async void ShowRestartDialog(long capturedIntent)
    {
        if (IsShowingRestartDialog)
        {
            return;
        }
        IsShowingRestartDialog = true;
        try
        {
            var r = await new ContentDialog()
            {
                Title = "需要重启",
                Content = "部分设置需要重启以应用更改。",
                PrimaryButtonText = "重启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            }.ShowAsync(DialogWindow);
            if (!CanApplyConfirmedRestart(r == ContentDialogResult.Primary, capturedIntent,
                    Volatile.Read(ref _settingsAccessIntent), _settingsAccessGate.IsAuthorizedForCurrentContext()))
                return;
            AppBase.Current.Restart();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法显示重启确认。");
        }
        finally
        {
            IsShowingRestartDialog = false;
        }
    }

    private void CommandBindingRestartApp_OnExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        RequestRestart();
    }

    /// <summary>宿主转发 SettingsPageBase.RequestRestartCommand 时使用，与窗口内入口同一条流程。</summary>
    public void RequestRestart()
    {
        _ = RequestRestartAuthorizedAsync();
    }

    private async Task RequestRestartAuthorizedAsync()
    {
        try
        {
            var intent = BeginSettingsAccessIntent();
            if (!await _settingsAccessGate.EnsureAuthorizedAsync() || !IsCurrentSettingsAccessIntent(intent))
            {
                return;
            }
            ViewModel.IsRequestedRestart = true;
            ShowRestartDialog(intent);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法发起重启请求。");
        }
    }

    private void PopupButtonBase_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsPopupOpen = false;
    }

    private void MenuItemExperimentalSettings_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsPopupOpen = false;
        _ = OpenDrawerAuthorizedAsync(() => this.FindResource("ExperimentalSettings"));
    }

    private async void MenuItemExitManagement_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        try
        {
            await ManagementService.ExitManagementAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法退出管理。");
            _ = CommonTaskDialogs.ShowDialog("无法退出管理", $"无法退出管理：{ex.Message}", DialogWindow);
        }
    }

    private async void MenuItemAppLogs_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        App.GetService<AppLogsWindow>().Open();
    }

    private async void MenuItemExportDiagnosticInfo_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        var message = new ToastMessage()
        {
            Message = "正在导出诊断信息…",
            CanUserClose = false,
            AutoClose = false,
        };
        try
        {
            var r = await new TaskDialog()
            {
                Header = "导出诊断信息",
                Content = "您正在导出应用的诊断数据。导出的诊断数据将包含应用 30 天内产生的日志、系统及环境信息、应用设置、当前加载的档案、所使用的插件（如有）和集控设置（如有），可能包含敏感信息，请在导出后注意检查。",
                XamlRoot = DialogWindow,
                Buttons =
                {
                    new TaskDialogButton("取消", false),
                    new TaskDialogButton("继续", true)
                    {
                        IsDefault = true
                    }
                }
            }.ShowAsync();

            if (!Equals(r, true))
                return;

            this.ShowToast(message);
            PopupHelper.DisableAllPopups();
            var file = await PlatformServices.FilePickerService.SaveFilePickerAsync(new FilePickerSaveOptions()
            {
                Title = "导出诊断数据",
                SuggestedStartLocation =
                    await StorageProvider.TryGetFolderFromPathAsync(
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
                FileTypeChoices =
                [
                    new FilePickerFileType("压缩文件")
                    {
                        Patterns = ["*.zip"]
                    }
                ]
            }, DialogWindow);
            PopupHelper.RestoreAllPopups();
            if (file == null)
            {
                return;
            }

            await DiagnosticService.ExportDiagnosticData(file);
            this.ShowSuccessToast($"已导出诊断信息到 {file}。");
        }
        catch (Exception exception)
        {
            this.ShowErrorToast("无法导出诊断信息", exception);
        }
        finally
        {
            message.Close();
        }
    }

    private async void MenuItemOpenLogFolder_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        ClassIsland.Helpers.ShellFolderHelper.OpenDirectory(CommonDirectories.AppLogFolderPath);
    }

    private async void MenuItemOpenAppFolder_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        ClassIsland.Helpers.ShellFolderHelper.OpenDirectory(AppContext.BaseDirectory);
    }

    private async void MenuItemDebugWindowRule_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        IAppHost.GetService<WindowRuleDebugWindow>().Show();
    }

    private async void MenuItemOpenDataFolder_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        ClassIsland.Helpers.ShellFolderHelper.OpenDirectory(CommonDirectories.AppRootFolderPath);
    }

    private async void MenuItemAddDesktopShortcut_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        try
        {
            await ShortcutHelpers.CreateDesktopShortcutAsync();
            this.ShowSuccessToast("已创建桌面快捷方式。");
        }
        catch (Exception exception)
        {
            this.ShowErrorToast("无法创建桌面快捷方式", exception);
        }
    }

    private async void MenuItemAddStartMenuShortcut_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        try
        {
            await ShortcutHelpers.CreateStartMenuShortcutAsync();
            this.ShowSuccessToast("已创建开始菜单快捷方式。");
        }
        catch (Exception exception)
        {
            this.ShowErrorToast("无法创建开始菜单快捷方式", exception);
        }
    }

    private async void MenuItemAddClassSwapShortcut_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        if (!PlatformServices.DesktopService.IsUrlSchemeRegistered)
        {
            var urlDialogResult = await new TaskDialog()
            {
                Header = "创建快捷换课快捷方式",
                Content = "快捷换课快捷方式需要启用【注册 Url 协议】选项才能工作。您要启用它吗？",
                XamlRoot = DialogWindow,
                Buttons =
                {
                    new TaskDialogButton("取消", false),
                    new TaskDialogButton("启用", true)
                    {
                        IsDefault = true
                    }
                }
            }.ShowAsync();
            if (!Equals(urlDialogResult, true))
            {
                return;
            }

            PlatformServices.DesktopService.IsUrlSchemeRegistered = true;
        }
        PopupHelper.DisableAllPopups();
        var file = await PlatformServices.FilePickerService.SaveFilePickerAsync(new FilePickerSaveOptions()
        {
            SuggestedFileName = "快捷换课.url",
            SuggestedStartLocation =
                await StorageProvider.TryGetFolderFromPathAsync(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
            FileTypeChoices = [
                new FilePickerFileType("快捷方式")
                {
                    Patterns = ["*.url"]
                }
            ]
        }, DialogWindow);
        PopupHelper.RestoreAllPopups();
        if (file == null)
        {
            return;
        }

        try
        {
            await ShortcutHelpers.CreateClassSwapShortcutAsync(file);
            this.ShowSuccessToast($"已创建快捷换课图标到 {file}。");
        }
        catch (Exception exception)
        {
            this.ShowErrorToast("无法创建快捷换课图标", exception);
        }
        
    }

    private async void MenuItemRestartToRecovery_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        if (!await ManagementService.AuthorizeByLevel(ManagementService.CredentialConfig.ExitApplicationAuthorizeLevel))
        {
            return;
        }
        AppBase.Current.Restart(["-m", "-r"]);
    }

    public Control? GetPage(Type srcType)
    {
        return Activator.CreateInstance(srcType) as Control;
    }

    public Control? GetPageFromObject(object target)
    {
        if (target is not SettingsWindowNavigationData data)
        {
            return null;
        }

        var page = GetPage(data.Info.Id, out var cached);
        if (data.Transaction is ITransactionTracer transaction)
        {
            transaction.SetTag("cache.hit", cached.ToString());
            transaction.SetTag("cache.policy", SettingsService.Settings.SettingsPagesCachePolicy.ToString());
        }

        if (page != null)
        {
            page.NavigationUri = data.NavigateUri;
        }
        return page;
    }

    private async void NavigationView_OnItemInvoked(object? sender, NavigationViewItemInvokedEventArgs e)
    {
        if (e.InvokedItemContainer is NavigationViewItem navItem && navItem.Tag is SettingsPageInfo info)
        {
            await CoreNavigate(info);
        }
    }

    private void NavigationView_OnBackRequested(object? sender, NavigationViewBackRequestedEventArgs e)
    {
        NavigationFrame.GoBack();
    }

    private void TogglePaneButton_OnClick(object? sender, RoutedEventArgs e)
    {
        NavigationView.IsPaneOpen = !NavigationView.IsPaneOpen;
    }

    private async void MenuItemDataTransfer_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        await IAppHost.GetService<DataTransferWindow>().ShowDialog(DialogWindow);
    }

    private async void MenuItemOpenManagementSettingsPage_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        IAppHost.GetService<IUriNavigationService>().NavigateWrapped(new Uri("classisland://app/settings/management?ci_keepHistory=true"));
    }

    private async void MenuItemJoinManagement_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!await EnsureCommandAuthorizedAsync()) return;
        var dialog = new JoinManagementDialog();
        await dialog.ShowDialog(DialogWindow);
    }

    private void BackButton_OnClick(object? sender, RoutedEventArgs e)
    {
        NavigationFrame.GoBack();
    }

    private void SelectNavigationItem(SettingsPageInfo info)
    {
        var item = ViewModel.FlattenNavigationItemsCache
            .FirstOrDefault(x => Equals(x.Tag, info));
        if (NavigationView.MenuItems.Contains(item))
        {
            NavigationView.SelectedItem = item;
        } else if (NavigationView.MenuItems
                   .OfType<NavigationViewItem>()
                   .FirstOrDefault(x => x.MenuItems.Contains(item))
                   is {} parent)
        {
            parent.IsChildSelected = true;
            var isFirstNavigated = _isFirstNavigated;
            Dispatcher.UIThread.Post(() =>
            {
                if (!isFirstNavigated)
                {
                    parent.IsExpanded = true;
                }
                NavigationView.SelectedItem = item;
            });
        }
        
        foreach (var i in ViewModel.FlattenNavigationItemsCache.Where(x => !Equals(x.Tag, info)))
        {
            i.IsSelected = false;
        }
    }

    private void Control_OnLoaded(object? sender, RoutedEventArgs e)
    {   
        
    }
}
