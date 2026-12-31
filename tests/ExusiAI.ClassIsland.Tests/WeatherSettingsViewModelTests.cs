using System.Collections.Concurrent;
using System.ComponentModel;
using System.Threading;
using Avalonia.Controls.Templates;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Weather;
using ClassIsland.Models;
using ClassIsland.Services;
using ClassIsland.ViewModels.SettingsPages;

namespace ExusiAI.ClassIsland.Tests;

public sealed class WeatherSettingsViewModelTests
{
    [Fact]
    public void ActivateIsIdempotentAndDeactivateUnsubscribes()
    {
        using var harness = new Harness();
        var viewModel = harness.ViewModel;

        viewModel.Activate();
        viewModel.Activate();

        Assert.True(viewModel.IsActive);
        Assert.Equal(1, harness.Weather.SubscriberCount);
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-5));
        Assert.Equal(1, harness.Ui.PendingCount);
        Assert.False(viewModel.HasWeatherData);
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.True(viewModel.HasWeatherData);
        Assert.Contains("上次更新", viewModel.WeatherUpdatedAtText);

        viewModel.Deactivate();
        viewModel.Deactivate();
        Assert.False(viewModel.IsActive);
        Assert.Equal(0, harness.Weather.SubscriberCount);

        var before = harness.Ui.PendingCount;
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-1));
        harness.Weather.Raise(nameof(IWeatherService.LastWeatherInfo));
        harness.Settings.Settings.WeatherLocationSource = 1;
        Assert.Equal(before, harness.Ui.PendingCount);
        Assert.Equal(0, harness.Ui.RunPending());

        viewModel.Activate();
        Assert.Equal(1, harness.Weather.SubscriberCount);
    }

    [Fact]
    public async Task BackgroundNotificationsAreQueuedForTheUiThread()
    {
        using var harness = new Harness();
        var viewModel = harness.ViewModel;
        viewModel.Activate();
        var uiThread = Environment.CurrentManagedThreadId;
        var eventThread = 0;
        harness.Weather.NotificationThread = () => eventThread = Environment.CurrentManagedThreadId;

        await Task.Run(() => harness.Weather.Raise(nameof(IWeatherService.LastWeatherInfo)));

        Assert.NotEqual(uiThread, eventThread);
        Assert.Equal(1, harness.Ui.PendingCount);
        Assert.False(viewModel.HasWeatherData);
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.False(viewModel.HasWeatherData);

        var fresh = WeatherAt(DateTimeOffset.Now.AddMinutes(-5));
        await Task.Run(() => harness.Settings.Settings.LastWeatherInfo = fresh);
        Assert.Equal(1, harness.Ui.PendingCount);
        Assert.False(viewModel.HasWeatherData);
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.True(viewModel.HasWeatherData);
    }

    [Fact]
    public void EventDrivenRecalculationDetectsStaleCache()
    {
        using var harness = new Harness();
        harness.ViewModel.Activate();

        harness.Settings.Settings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-31));
        Assert.Equal(1, harness.Ui.RunPending());

        Assert.True(harness.ViewModel.HasWeatherData);
        Assert.True(harness.ViewModel.IsWeatherStatusError);
        Assert.Contains("过期", harness.ViewModel.WeatherStatusText);
    }

    [Fact]
    public void DeactivationDropsAlreadyQueuedUpdate()
    {
        using var harness = new Harness();
        harness.ViewModel.Activate();
        var initialStatus = harness.ViewModel.WeatherStatusText;
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-5));
        Assert.Equal(1, harness.Ui.PendingCount);

        harness.ViewModel.Deactivate();
        Assert.Equal(1, harness.Ui.RunPending());

        Assert.False(harness.ViewModel.HasWeatherData);
        Assert.Equal(initialStatus, harness.ViewModel.WeatherStatusText);
    }

    [Fact]
    public void ReplacingSettingsRewiresTheSubscription()
    {
        using var harness = new Harness();
        var viewModel = harness.ViewModel;
        viewModel.Activate();
        var oldSettings = harness.Settings.Settings;
        var newSettings = new Settings { WeatherLocationSource = 1 };

        harness.Settings.Settings = newSettings;
        Assert.Equal(1, harness.Ui.PendingCount);
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.Equal(1, viewModel.SelectedLocationSource);

        oldSettings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-5));
        Assert.Equal(0, harness.Ui.PendingCount);
        newSettings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-5));
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.True(viewModel.HasWeatherData);

        viewModel.Deactivate();
        newSettings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-1));
        Assert.Equal(0, harness.Ui.PendingCount);
    }

    [Fact]
    public async Task RefreshFailureClearsWhenNewerWeatherDataSucceeds()
    {
        using var harness = new Harness();
        harness.ViewModel.Activate();
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-5));
        harness.Ui.RunPending();
        harness.Weather.QueryResult = new WeatherQueryResult { IsSuccess = false, ErrorMessage = "网络不可用" };

        var result = await harness.ViewModel.RefreshWeatherWithResultAsync();

        Assert.False(result.IsSuccess);
        Assert.True(harness.ViewModel.IsWeatherStatusError);
        Assert.Contains("刷新失败", harness.ViewModel.WeatherStatusText);
        Assert.Contains("网络不可用", harness.ViewModel.WeatherStatusText);

        // 同一份缓存再次发出通知，不应无故清掉刚发生的失败。
        harness.Weather.Raise(nameof(IWeatherService.IsWeatherRefreshed));
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.True(harness.ViewModel.IsWeatherStatusError);
        Assert.Contains("刷新失败", harness.ViewModel.WeatherStatusText);
        Assert.Contains("当前显示上次缓存的天气", harness.ViewModel.WeatherStatusText);

        // 自动刷新拿到更新的缓存后，旧错误必须清掉，不能被后续通知永久固化。
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(DateTimeOffset.Now.AddMinutes(-1));
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.False(harness.ViewModel.IsWeatherStatusError);
        Assert.DoesNotContain("刷新失败", harness.ViewModel.WeatherStatusText);

        // 显式刷新成功即使缓存时间没有变化，也要清掉本次错误。
        harness.Weather.QueryResult = new WeatherQueryResult { IsSuccess = false, ErrorMessage = "超时" };
        await harness.ViewModel.RefreshWeatherWithResultAsync();
        Assert.True(harness.ViewModel.IsWeatherStatusError);
        harness.Weather.QueryResult = new WeatherQueryResult { IsSuccess = true };
        await harness.ViewModel.RefreshWeatherWithResultAsync();
        Assert.False(harness.ViewModel.IsWeatherStatusError);
        Assert.DoesNotContain("刷新失败", harness.ViewModel.WeatherStatusText);
    }

    [Fact]
    public async Task LateOlderRefreshCannotOverwriteNewerSuccessOrRefreshingIndicator()
    {
        using var harness = new Harness();
        harness.ViewModel.Activate();
        var first = new TaskCompletionSource<WeatherQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<WeatherQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        harness.Weather.QueryHandler = () => Interlocked.Increment(ref call) == 1 ? first.Task : second.Task;

        var oldRefresh = harness.ViewModel.RefreshWeatherWithResultAsync();
        var newRefresh = harness.ViewModel.RefreshWeatherWithResultAsync();
        Assert.True(harness.ViewModel.IsRefreshingWeather);
        second.SetResult(new WeatherQueryResult { IsSuccess = true });
        await newRefresh;
        Assert.False(harness.ViewModel.IsRefreshingWeather);
        Assert.False(harness.ViewModel.IsWeatherStatusError);

        first.SetResult(new WeatherQueryResult { IsSuccess = false, ErrorMessage = "旧请求失败" });
        await oldRefresh;
        Assert.False(harness.ViewModel.IsRefreshingWeather);
        Assert.False(harness.ViewModel.IsWeatherStatusError);
        Assert.DoesNotContain("旧请求失败", harness.ViewModel.WeatherStatusText);
    }

    [Fact]
    public async Task CityChangeAndReenteringPageInvalidateLateRefreshFailure()
    {
        using var harness = new Harness();
        harness.ViewModel.Activate();
        harness.Settings.Settings.CityId = "city-a";
        var first = new TaskCompletionSource<WeatherQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Weather.QueryHandler = () => first.Task;
        var oldRefresh = harness.ViewModel.RefreshWeatherWithResultAsync();
        harness.Settings.Settings.CityId = "city-b";
        first.SetResult(new WeatherQueryResult { IsSuccess = false, ErrorMessage = "城市A旧错误" });
        await oldRefresh;
        Assert.False(harness.ViewModel.IsRefreshingWeather);
        Assert.False(harness.ViewModel.IsWeatherStatusError);
        Assert.DoesNotContain("城市A旧错误", harness.ViewModel.WeatherStatusText);

        var second = new TaskCompletionSource<WeatherQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Weather.QueryHandler = () => second.Task;
        var leavingRefresh = harness.ViewModel.RefreshWeatherWithResultAsync();
        harness.ViewModel.Deactivate();
        Assert.False(harness.ViewModel.IsRefreshingWeather);
        harness.ViewModel.Activate();
        Assert.False(harness.ViewModel.IsRefreshingWeather);
        second.SetResult(new WeatherQueryResult { IsSuccess = false, ErrorMessage = "离页迟到错误" });
        await leavingRefresh;
        Assert.False(harness.ViewModel.IsWeatherStatusError);
        Assert.DoesNotContain("离页迟到错误", harness.ViewModel.WeatherStatusText);
    }

    [Fact]
    public void StaleTimerRecalculatesAfterThresholdAndDeactivationStopsIt()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var harness = new Harness(time);
        harness.ViewModel.Activate();
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(time.GetLocalNow().AddMinutes(-29));
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.False(harness.ViewModel.IsWeatherStatusError);

        var timer = Assert.Single(time.ActiveTimers);
        Assert.InRange(timer.LastDueTime, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        time.Advance(TimeSpan.FromMinutes(2));
        timer.Fire();
        Assert.Equal(1, harness.Ui.PendingCount);
        Assert.False(harness.ViewModel.IsWeatherStatusError);
        Assert.Equal(1, harness.Ui.RunPending());
        Assert.True(harness.ViewModel.IsWeatherStatusError);
        Assert.Contains("过期", harness.ViewModel.WeatherStatusText);
        Assert.True(timer.IsDisposed);

        // 新缓存会重新计时；离页后必须停止，不能再推送旧提示。
        harness.Settings.Settings.LastWeatherInfo = WeatherAt(time.GetLocalNow().AddMinutes(-5));
        Assert.Equal(1, harness.Ui.RunPending());
        var secondTimer = Assert.Single(time.ActiveTimers);
        harness.ViewModel.Deactivate();
        Assert.True(secondTimer.IsDisposed);
        time.Advance(TimeSpan.FromMinutes(40));
        secondTimer.Fire();
        Assert.Equal(0, harness.Ui.PendingCount);
        Assert.False(harness.ViewModel.IsWeatherStatusError);
    }

    private static WeatherInfo WeatherAt(DateTimeOffset time) => new()
    {
        UpdateTimeUnix = time.ToUnixTimeMilliseconds()
    };

    private sealed class Harness : IDisposable
    {
        public Harness(TimeProvider? timeProvider = null)
        {
            Settings = new SettingsService(null!, null!) { Settings = new Settings() };
            Weather = new WeatherServiceStub();
            Ui = new QueueDispatcher();
            ViewModel = new WeatherSettingsViewModel(Settings, null!, Weather, null!, Ui.Post, timeProvider);
        }

        public SettingsService Settings { get; }
        public WeatherServiceStub Weather { get; }
        public QueueDispatcher Ui { get; }
        public WeatherSettingsViewModel ViewModel { get; }

        public void Dispose() => ViewModel.Deactivate();
    }

    private sealed class QueueDispatcher
    {
        private readonly ConcurrentQueue<Action> pending = new();

        public int PendingCount => pending.Count;
        public void Post(Action action) => pending.Enqueue(action);

        public int RunPending()
        {
            var count = 0;
            while (pending.TryDequeue(out var action))
            {
                action();
                count++;
            }

            return count;
        }
    }

    private sealed class WeatherServiceStub : IWeatherService
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public Action? NotificationThread { get; set; }
        public int SubscriberCount => PropertyChanged?.GetInvocationList().Length ?? 0;
        public List<XiaomiWeatherStatusCodeItem> WeatherStatusList { get; set; } = new();
        public bool IsWeatherRefreshed { get; set; }
        public WeatherInfo? LastWeatherInfo { get; set; }
        public IDataTemplate? SelectedWeatherIconTemplate => null;
        public WeatherQueryResult QueryResult { get; set; } = new() { IsSuccess = true };
        public Func<Task<WeatherQueryResult>>? QueryHandler { get; set; }

        public Task QueryWeatherAsync() => Task.CompletedTask;
        public Task<WeatherQueryResult> QueryWeatherWithResultAsync() => QueryHandler?.Invoke() ?? Task.FromResult(QueryResult);
        public string GetWeatherTextByCode(string code) => "晴";
        public Task<List<City>> GetCitiesByName(string name) => Task.FromResult(new List<City>());

        public void Raise(string? propertyName)
        {
            NotificationThread?.Invoke();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now;

        public ManualTimeProvider(DateTimeOffset now) => this.now = now.ToUniversalTime();

        public List<ManualTimer> Timers { get; } = new();
        public IEnumerable<ManualTimer> ActiveTimers => Timers.Where(timer => !timer.IsDisposed);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime, period);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly TimerCallback callback;
        private readonly object? state;

        public ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            this.callback = callback;
            this.state = state;
            LastDueTime = dueTime;
            LastPeriod = period;
        }

        public TimeSpan LastDueTime { get; private set; }
        public TimeSpan LastPeriod { get; private set; }
        public bool IsDisposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (IsDisposed)
                return false;
            LastDueTime = dueTime;
            LastPeriod = period;
            return true;
        }

        public void Fire()
        {
            if (!IsDisposed)
                callback(state);
        }

        public void Dispose() => IsDisposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
