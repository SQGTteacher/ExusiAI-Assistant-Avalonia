using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ClassIsland.Core.Models.Weather;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Models;
using ClassIsland.Platforms.Abstraction.Services;
using ClassIsland.Services;
using ClassIsland.Views.SettingPages;
using Microsoft.Extensions.Logging;

namespace ClassIsland.ViewModels.SettingsPages;

public partial class WeatherSettingsViewModel : ObservableRecipient
{
    private static readonly TimeSpan WeatherStaleAfter = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxWeatherStaleTimerDelay = TimeSpan.FromHours(1);

    private readonly SettingsService _settingsService;
    private readonly ILocationService _locationService;
    private readonly IWeatherService _weatherService;
    private readonly ILogger<WeatherSettingsPage> _logger;
    private readonly Action<Action> _dispatchToUi;
    private readonly TimeProvider _timeProvider;
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly object _weatherStaleTimerGate = new();
    private Settings? _subscribedSettings;
    private ITimer? _weatherStaleTimer;
    private string _pendingSearchText = string.Empty;
    private int _activeGeneration;
    private int _nextGeneration;
    private string? _lastRefreshError;
    private long _lastRefreshErrorWeatherUpdateUnix;
    private int _nextRefreshRequestId;
    private int _latestRefreshRequestId;

    public SettingsService SettingsService => _settingsService;
    public ILocationService LocationService => _locationService;
    public IWeatherService WeatherService => _weatherService;
    public ILogger<WeatherSettingsPage> Logger => _logger;
    /// <summary>页面 Loaded 后为 true；Unloaded 后为 false。</summary>
    public bool IsActive => Volatile.Read(ref _activeGeneration) != 0;

    [ObservableProperty] private List<City> _citySearchResults = new();
    [ObservableProperty] private bool _hasWeatherData;
    [ObservableProperty] private string _weatherUpdatedAtText = "尚无天气数据";
    [ObservableProperty] private string _weatherStatusText = "尚无天气数据。点击右上角的刷新按钮获取当前天气。";
    [ObservableProperty] private bool _isWeatherStatusError;
    [ObservableProperty] private bool _isSearchingWeather;
    [ObservableProperty] private bool _isRefreshingWeather;
    [ObservableProperty] private bool _isLocationUpdating;
    [ObservableProperty] private int _selectedLocationSource;
    [ObservableProperty] private bool _hideLocationPos = true;
    public bool IsLocationPosVisible => !_hideLocationPos;
        partial void OnHideLocationPosChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLocationPosVisible));
    }


    public WeatherSettingsViewModel(
        SettingsService settingsService,
        ILocationService locationService,
        IWeatherService weatherService,
        ILogger<WeatherSettingsPage> logger)
        : this(settingsService, locationService, weatherService, logger,
            static action => Dispatcher.UIThread.Post(action), null)
    {
    }

    // 测试通过这个重载注入同步/排队 UI 调度器，避免在非 Avalonia 测试进程里启动 UI 循环。
    internal WeatherSettingsViewModel(
        SettingsService settingsService,
        ILocationService locationService,
        IWeatherService weatherService,
        ILogger<WeatherSettingsPage> logger,
        Action<Action> dispatchToUi,
        TimeProvider? timeProvider = null)
    {
        _settingsService = settingsService;
        _locationService = locationService;
        _weatherService = weatherService;
        _logger = logger;
        _dispatchToUi = dispatchToUi ?? throw new ArgumentNullException(nameof(dispatchToUi));
        _timeProvider = timeProvider ?? TimeProvider.System;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

        SelectedLocationSource = settingsService.Settings.WeatherLocationSource;
    }

    /// <summary>页面进入可视状态时订阅一次；重复 Loaded 不会叠加处理器。</summary>
    public void Activate()
    {
        if (IsActive)
        {
            return;
        }

        Volatile.Write(ref _activeGeneration, Interlocked.Increment(ref _nextGeneration));
        _weatherService.PropertyChanged += OnWeatherServicePropertyChanged;
        _settingsService.PropertyChanged += OnSettingsServicePropertyChanged;
        AttachSettingsSubscription();
        SelectedLocationSource = _settingsService.Settings.WeatherLocationSource;
        RecalculateWeatherStatus(_lastRefreshError);
    }

    /// <summary>页面离开可视树时停止订阅；排队但尚未执行的 UI 更新也会被代际检查丢弃。</summary>
    public void Deactivate()
    {
        if (!IsActive)
        {
            return;
        }

        Volatile.Write(ref _activeGeneration, 0);
        // 离页使当前请求失去界面更新权，已排队或仍在等待的旧刷新不能在重进后恢复“正在刷新”或回写错误。
        Volatile.Write(ref _latestRefreshRequestId, Interlocked.Increment(ref _nextRefreshRequestId));
        IsRefreshingWeather = false;
        _weatherService.PropertyChanged -= OnWeatherServicePropertyChanged;
        _settingsService.PropertyChanged -= OnSettingsServicePropertyChanged;
        DetachSettingsSubscription();
        _searchDebounceTimer.Stop();
        DisposeWeatherStaleTimer();
    }

    private void AttachSettingsSubscription()
    {
        var settings = _settingsService.Settings;
        if (ReferenceEquals(_subscribedSettings, settings))
        {
            return;
        }

        DetachSettingsSubscription();
        _subscribedSettings = settings;
        settings.PropertyChanged += OnWeatherSettingsPropertyChanged;
    }

    private void DetachSettingsSubscription()
    {
        if (_subscribedSettings is not null)
        {
            _subscribedSettings.PropertyChanged -= OnWeatherSettingsPropertyChanged;
            _subscribedSettings = null;
        }
    }

    private static bool IsWeatherStatusProperty(string? propertyName) =>
        string.IsNullOrEmpty(propertyName) ||
        propertyName == nameof(IWeatherService.LastWeatherInfo) ||
        propertyName == nameof(IWeatherService.IsWeatherRefreshed);

    private void OnWeatherServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsWeatherStatusProperty(e.PropertyName))
        {
            ScheduleWeatherStatusUpdate();
        }
    }

    private void OnWeatherSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsWeatherStatusProperty(e.PropertyName))
        {
            ScheduleWeatherStatusUpdate();
            return;
        }

        if (e.PropertyName == nameof(Settings.WeatherLocationSource))
        {
            ScheduleSelectedLocationSourceUpdate();
        }
    }

    private void OnSettingsServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(SettingsService.Settings)))
        {
            return;
        }

        var generation = Volatile.Read(ref _activeGeneration);
        if (generation == 0)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            if (generation != Volatile.Read(ref _activeGeneration))
            {
                return;
            }

            AttachSettingsSubscription();
            SelectedLocationSource = _settingsService.Settings.WeatherLocationSource;
            RecalculateWeatherStatus(_lastRefreshError);
        });
    }

    private void ScheduleWeatherStatusUpdate()
    {
        var generation = Volatile.Read(ref _activeGeneration);
        if (generation == 0)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            if (generation == Volatile.Read(ref _activeGeneration))
            {
                RecalculateWeatherStatus(_lastRefreshError);
            }
        });
    }

    private void ScheduleSelectedLocationSourceUpdate()
    {
        var generation = Volatile.Read(ref _activeGeneration);
        if (generation == 0)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            if (generation == Volatile.Read(ref _activeGeneration))
            {
                SelectedLocationSource = _settingsService.Settings.WeatherLocationSource;
            }
        });
    }

    public async Task InitializeAsync()
    {
        try
        {
            CitySearchResults = await _weatherService.GetCitiesByName(string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化搜索失败");
        }
    }

    public void OnSearchTextChanged(string? searchText)
    {
        _pendingSearchText = searchText ?? string.Empty;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private async void SearchDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();
        IsSearchingWeather = true;
        try
        {
            CitySearchResults = await _weatherService.GetCitiesByName(_pendingSearchText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "搜索城市失败");
        }
        finally
        {
            IsSearchingWeather = false;
        }
    }

    [RelayCommand]
    private async Task RefreshWeatherAsync()
    {
        await RefreshWeatherWithResultAsync();
    }

    public async Task<WeatherQueryResult> RefreshWeatherWithResultAsync()
    {
        var generation = Volatile.Read(ref _activeGeneration);
        var requestId = Interlocked.Increment(ref _nextRefreshRequestId);
        Volatile.Write(ref _latestRefreshRequestId, requestId);
        var context = CaptureWeatherRequestContext();
        if (generation != 0) IsRefreshingWeather = true;

        bool OwnsRefreshUi() => generation != 0
            && generation == Volatile.Read(ref _activeGeneration)
            && requestId == Volatile.Read(ref _latestRefreshRequestId);

        try
        {
            var result = await _weatherService.QueryWeatherWithResultAsync();
            // 只有当前页面代次中的最新请求且城市/坐标输入未变，才能把结果写成当前提示。
            if (OwnsRefreshUi() && string.Equals(context, CaptureWeatherRequestContext(), StringComparison.Ordinal))
                UpdateWeatherStatus(result.IsSuccess ? null : result.ErrorMessage);
            return result;
        }
        catch (Exception ex)
        {
            if (OwnsRefreshUi() && string.Equals(context, CaptureWeatherRequestContext(), StringComparison.Ordinal))
                UpdateWeatherStatus(ex.Message);
            throw;
        }
        finally
        {
            // 最新请求即使是旧城市/被取消，也必须结束自己的刷新指示灯；迟到的旧请求不能替新请求清除它。
            if (OwnsRefreshUi()) IsRefreshingWeather = false;
        }
    }

    /// <summary>请求输入的稳定快照；定位自动刷新会由服务更新经纬度，故该模式只以位置来源为身份。</summary>
    private string CaptureWeatherRequestContext()
    {
        var settings = _settingsService.Settings;
        if (settings.WeatherLocationSource == 1)
        {
            return settings.AutoRefreshWeatherLocation
                ? "location|auto"
                : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"location|{settings.WeatherLongitude:R}|{settings.WeatherLatitude:R}");
        }

        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{settings.WeatherLocationSource}|{settings.CityId}");
    }

    /// <summary>
    /// 刷新页面上的天气状态说明。只描述当前缓存与上一次查询结果，不改变天气获取算法。
    /// </summary>
    public void UpdateWeatherStatus(string? refreshError = null)
    {
        _lastRefreshError = refreshError;
        if (refreshError is not null)
        {
            // 旧错误只对当时那份缓存负责；之后 LastWeatherInfo 有更新成功就自动清掉红字。
            _lastRefreshErrorWeatherUpdateUnix = _settingsService.Settings.LastWeatherInfo.UpdateTimeUnix;
        }
        RecalculateWeatherStatus(refreshError);
    }

    private void RecalculateWeatherStatus(string? refreshError)
    {
        var info = _settingsService.Settings.LastWeatherInfo;
        if (refreshError is not null && info.UpdateTimeUnix > _lastRefreshErrorWeatherUpdateUnix)
        {
            _lastRefreshError = null;
            refreshError = null;
        }

        HasWeatherData = info.UpdateTimeUnix > 0;
        if (!HasWeatherData)
        {
            WeatherUpdatedAtText = "尚无天气数据";
            WeatherStatusText = refreshError is null
                ? "尚无天气数据。点击右上角的刷新按钮获取当前天气。"
                : $"刷新失败：{refreshError}";
            IsWeatherStatusError = refreshError is not null;
            ScheduleWeatherStaleTimer();
            return;
        }

        var age = _timeProvider.GetLocalNow().LocalDateTime - info.UpdateTime;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        WeatherUpdatedAtText = $"上次更新 {info.UpdateTime:M月d日 HH:mm}";
        if (refreshError is not null)
        {
            WeatherStatusText = $"刷新失败：{refreshError}。当前显示上次缓存的天气，可稍后重试。";
            IsWeatherStatusError = true;
        }
        else if (age >= WeatherStaleAfter)
        {
            WeatherStatusText = $"当前显示的是 {Math.Max(1, (int)Math.Floor(age.TotalMinutes))} 分钟前的缓存天气，可能已经过期。点击刷新可获取最新天气。";
            IsWeatherStatusError = true;
        }
        else
        {
            WeatherStatusText = "当前显示的是最近一次获取的天气缓存；如果网络不可用，会保留上次的结果。";
            IsWeatherStatusError = false;
        }

        ScheduleWeatherStaleTimer();
    }

    private void ScheduleWeatherStaleTimer()
    {
        var generation = Volatile.Read(ref _activeGeneration);
        if (generation == 0)
        {
            DisposeWeatherStaleTimer();
            return;
        }

        var info = _settingsService.Settings.LastWeatherInfo;
        var due = info.UpdateTimeUnix > 0
            ? info.UpdateTime + WeatherStaleAfter - _timeProvider.GetLocalNow().LocalDateTime
            : TimeSpan.Zero;
        if (due <= TimeSpan.Zero)
        {
            DisposeWeatherStaleTimer();
            return;
        }

        var delay = due > MaxWeatherStaleTimerDelay ? MaxWeatherStaleTimerDelay : due;
        lock (_weatherStaleTimerGate)
        {
            if (generation != Volatile.Read(ref _activeGeneration))
                return;
            if (_weatherStaleTimer is null)
                _weatherStaleTimer = _timeProvider.CreateTimer(
                    static state =>
                    {
                        var viewModel = (WeatherSettingsViewModel)state!;
                        viewModel.OnWeatherStaleTimer();
                    },
                    this, delay, Timeout.InfiniteTimeSpan);
            else
                _weatherStaleTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnWeatherStaleTimer()
    {
        var generation = Volatile.Read(ref _activeGeneration);
        if (generation == 0)
            return;
        _dispatchToUi(() =>
        {
            if (generation == Volatile.Read(ref _activeGeneration))
                RecalculateWeatherStatus(_lastRefreshError);
        });
    }

    private void DisposeWeatherStaleTimer()
    {
        lock (_weatherStaleTimerGate)
        {
            _weatherStaleTimer?.Dispose();
            _weatherStaleTimer = null;
        }
    }

    public async Task SelectCityAsync(City? city)
    {
        if (city == null) return;
        _settingsService.Settings.CityName = city.Name;
        await RefreshWeatherAsync();
    }

    [RelayCommand]
    public async Task GetCurrentPositionAsync()
    {
        IsLocationUpdating = true;
        try
        {
            var pos = await _locationService.GetLocationAsync();
            _settingsService.Settings.WeatherLongitude = Math.Round(pos.Longitude, 4);
            _settingsService.Settings.WeatherLatitude = Math.Round(pos.Latitude, 4);
            await RefreshWeatherAsync();
        }
        finally
        {
            IsLocationUpdating = false;
        }
    }

    public void ShowLocationCoordinates()
    {
        HideLocationPos = false;
    }

    partial void OnSelectedLocationSourceChanged(int value)
    {
        if (value is not (0 or 1) ||
            value == _settingsService.Settings.WeatherLocationSource)
        {
            return;
        }
        _settingsService.Settings.WeatherLocationSource = value;
        if (value == 1)
        {
            _ = RefreshWeatherAsync();
        }
    }
}
