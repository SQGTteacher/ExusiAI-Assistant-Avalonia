using Microsoft.Extensions.Logging;

namespace ExusiAI.Infrastructure;

public sealed class FileLoggerProvider(IAppPaths paths) : ILoggerProvider
{
    private const int RetainedSessions = 10;
    private readonly object sync = new();
    private readonly string file = ResolveLogFile(paths);
    private bool disposed;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose() => disposed = true;

    private static string ResolveLogFile(IAppPaths paths)
    {
        var name = $"exusiai-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log";
        // 主目录不可写时退化到系统临时目录：受限环境（沙箱、服务账户）下 %LocalAppData%\ExusiAI
        // 整体只读，系统 Temp 是唯一还能写的位置，日志不能因此丢失。
        foreach (var directory in new[] { paths.LogsDirectory, Path.Combine(Path.GetTempPath(), "ExusiAI", "logs") })
        {
            try
            {
                Directory.CreateDirectory(directory);
                var probe = Path.Combine(directory, ".write-probe");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                var target = Path.Combine(directory, name);
                File.WriteAllText(target, string.Empty);
                Prune(directory);
                return target;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
            }
        }

        return string.Empty;
    }

    private static void Prune(string directory)
    {
        try
        {
            var files = new DirectoryInfo(directory).GetFiles("exusiai-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(RetainedSessions);
            foreach (var file in files)
            {
                try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Write(string category, LogLevel level, string message, Exception? exception)
    {
        if (disposed || string.IsNullOrEmpty(file))
        {
            return;
        }

        try
        {
            var line = $"{DateTimeOffset.Now:O} [{level}] {category}: {message}";
            if (exception is not null)
            {
                line += $" {exception.GetType().Name}: {exception.Message}";
            }

            lock (sync)
            {
                File.AppendAllText(file, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never take down the host.
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();
        public void Dispose() { }
    }
}
