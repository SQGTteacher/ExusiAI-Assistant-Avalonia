using System.Diagnostics;
using ClassIsland.Platforms.Abstraction.Services;
using Microsoft.Win32;

namespace ClassIsland.Platform.Windows.Services;

public class SystemEventsService : ISystemEventsService, IDisposable
{
    private int _disposed;
    private int _subscribed;
    public event EventHandler? TimeChanged;

    public SystemEventsService()
    {
        
        try
        {
            SystemEvents.TimeChanged += OnTimeChanged;
            Volatile.Write(ref _subscribed, 1);
        }
        catch (Exception exception)
        {
            // The WPF host can claim the process-wide SystemEvents window class before
            // the plugin copy runs, so registering it again fails. Time changes then
            // fall back to the polling performed by ExactTimeService.
            Trace.TraceWarning("System time change events are unavailable: {0}", exception.Message);
        }
    }

    private void OnTimeChanged(object? sender, EventArgs args)
    {
        if (Volatile.Read(ref _disposed) == 0) TimeChanged?.Invoke(sender, args);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (Interlocked.Exchange(ref _subscribed, 0) != 0)
            SystemEvents.TimeChanged -= OnTimeChanged;
        TimeChanged = null;
        GC.SuppressFinalize(this);
    }
    
}
