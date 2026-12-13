using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class SettingsHelper
{
    public static bool MatchesKeybinding(KeybindingDefinition binding, string displayGesture, string? query)
    {
        query = (query ?? string.Empty).Trim();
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
    public static bool CanLocateExecutable(string? command) => LocateExecutable(command) is not null;

    private static readonly string[] WindowsExecutableExtensions = [".exe", ".cmd", ".bat", ".com"];

    public static string NormalizeExecutablePath(string? command)
    {
        var trimmed = (command ?? string.Empty).Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"' &&
            !trimmed.AsSpan(1, trimmed.Length - 2).Contains('"'))
        {
            return trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    public static string? LocateExecutable(string? command, string? searchPath = null)
    {
        var normalized = NormalizeExecutablePath(command);
        if (normalized.Length == 0) return null;
        if (Path.IsPathFullyQualified(normalized)) return ResolveExecutableCandidate(normalized);
        if (Path.GetFileName(normalized) != normalized) return null;

        foreach (var directory in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var path = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path)) continue;
            if (ResolveExecutableCandidate(Path.Combine(path, normalized)) is { } resolved)
            {
                return resolved;
            }
        }

        return null;
    }

    private static string? ResolveExecutableCandidate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var ext = Path.GetExtension(path);
            if (WindowsExecutableExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                return File.Exists(path) ? path : null;
            }

            foreach (var candidateExt in WindowsExecutableExtensions)
            {
                var candidate = path + candidateExt;
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return File.Exists(path) && (File.GetUnixFileMode(path) & execute) != 0 ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
