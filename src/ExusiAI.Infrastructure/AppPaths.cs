namespace ExusiAI.Infrastructure;

public interface IAppPaths
{
    string ApplicationDirectory { get; }
    string UserDataDirectory { get; }
    string PackagesDirectory { get; }
    string LogsDirectory { get; }
    string SettingsDirectory { get; }
    string CacheDirectory { get; }
    string TempDirectory { get; }

    /// <summary>
    /// 插件私有数据根目录。每个插件在下面按 id 拥有独立子目录，卸载主程序不会删掉用户数据。
    /// </summary>
    string PluginDataDirectory { get; }
}

public sealed class AppPaths : IAppPaths
{
    /// <summary>
    /// 用户数据根的覆盖变量。设置后全部数据（配置、日志、插件数据、ClassIsland 会话数据）
    /// 都落在该目录下，用于便携部署、多实例并行和隔离的自动化测试。
    /// 未设置时保持原有的 %LOCALAPPDATA%\ExusiAI。
    /// </summary>
    public const string DataRootVariable = "EXUSIAI_DATA_ROOT";

    public AppPaths()
    {
        ApplicationDirectory = AppContext.BaseDirectory;
        var overridden = Environment.GetEnvironmentVariable(DataRootVariable);
        UserDataDirectory = string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExusiAI")
            : Path.GetFullPath(overridden);
        PackagesDirectory = Path.Combine(UserDataDirectory, "packages");
        LogsDirectory = Path.Combine(UserDataDirectory, "logs");
        SettingsDirectory = Path.Combine(UserDataDirectory, "settings");
        CacheDirectory = Path.Combine(UserDataDirectory, "cache");
        TempDirectory = Path.Combine(UserDataDirectory, "temp");
        PluginDataDirectory = Path.Combine(UserDataDirectory, "plugin-data");
    }

    public string ApplicationDirectory { get; }
    public string UserDataDirectory { get; }
    public string PackagesDirectory { get; }
    public string LogsDirectory { get; }
    public string SettingsDirectory { get; }
    public string CacheDirectory { get; }
    public string TempDirectory { get; }
    public string PluginDataDirectory { get; }

    public void EnsureDirectories()
    {
        foreach (var directory in new[]
        {
            UserDataDirectory, PackagesDirectory, LogsDirectory, SettingsDirectory, CacheDirectory, TempDirectory, PluginDataDirectory
        })
        {
            Directory.CreateDirectory(directory);
        }
    }
}
