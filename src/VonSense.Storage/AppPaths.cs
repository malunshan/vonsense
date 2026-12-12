namespace VonSense.Storage;

/// <summary>
/// 跨平台应用配置与数据目录解析（Windows / macOS / Linux），保证对 Git 仓库工作区零文件污染。
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? customBaseDirectory = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(customBaseDirectory)
            ? ResolveDefaultBaseDirectory()
            : Path.GetFullPath(customBaseDirectory);

        DatabasePath = Path.Combine(BaseDirectory, "vonsense.db");
        KeybindingsPath = Path.Combine(BaseDirectory, "keybindings.json");
    }

    public string BaseDirectory { get; }
    public string DatabasePath { get; }
    public string KeybindingsPath { get; }

    public void EnsureDirectoryExists()
    {
        Directory.CreateDirectory(BaseDirectory);
    }

    private static string ResolveDefaultBaseDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "VonSense");
        }

        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Application Support", "VonSense");
        }

        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdgConfig)
            ? xdgConfig
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "vonsense");
    }
}
