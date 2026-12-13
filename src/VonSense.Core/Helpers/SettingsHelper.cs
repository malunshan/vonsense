using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class SettingsHelper
{
    public static bool MatchesKeybinding(KeybindingDefinition binding, string displayGesture, string query)
    {
        query = query.Trim();
        if (query.Length == 0 || binding.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || binding.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
            || binding.CommandId.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var keys = query.Replace(" ", "");
        return displayGesture.Replace(" ", "").Contains(keys, StringComparison.OrdinalIgnoreCase)
            || binding.CurrentGesture.Contains(keys, StringComparison.OrdinalIgnoreCase);
    }

    // 仅检查路径和执行权限，不运行用户输入的程序。
    public static bool CanLocateExecutable(string command)
    {
        command = command.Trim();
        if (command.Length == 0) return false;
        if (Path.IsPathFullyQualified(command)) return IsExecutable(command);
        if (Path.GetFileName(command) != command) return false;

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = directory.Trim().Trim('"');
            if (Path.IsPathFullyQualified(path) && IsExecutable(Path.Combine(path, command))) return true;
        }

        return false;
    }

    private static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!Path.HasExtension(path)) path += ".exe";
            return File.Exists(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);
        }

        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return File.Exists(path) && (File.GetUnixFileMode(path) & execute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
