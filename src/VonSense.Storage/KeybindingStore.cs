using System.Text.Json;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Storage;

public sealed class KeybindingStore : IKeybindingService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly IReadOnlyList<KeybindingDefinition> DefaultDefinitions =
    [
        new(AppCommandIds.ViewSource, "切换到「仅看源码」视图", "视图切换", "Primary+1", "Primary+1"),
        new(AppCommandIds.ViewDiff, "切换到「源码对比」视图", "视图切换", "Primary+2", "Primary+2"),
        new(AppCommandIds.ViewBlame, "切换到「Blame」视图", "视图切换", "Primary+3", "Primary+3"),
        new(AppCommandIds.ToggleDiffLayout, "切换左右分栏 / 单栏内联对比", "Diff 对比", "Primary+Shift+D", "Primary+Shift+D"),
        new(AppCommandIds.ToggleWhitespace, "切换忽略空白字符 (-w)", "Diff 对比", "Primary+Shift+W", "Primary+Shift+W"),
        new(AppCommandIds.NextHunk, "跳转到下一个 Diff 变更块", "Diff 对比", "Alt+Down", "Alt+Down"),
        new(AppCommandIds.PrevHunk, "跳转到上一个 Diff 变更块", "Diff 对比", "Alt+Up", "Alt+Up"),
        new(AppCommandIds.JumpDiffToSource, "从当前 Diff 行跳转到完整源码", "Diff 对比", "Primary+G", "Primary+G"),
        new(AppCommandIds.NavigateBack, "导航后退", "导航", "Alt+Left", "Alt+Left"),
        new(AppCommandIds.NavigateForward, "导航前进", "导航", "Alt+Right", "Alt+Right"),
        new(AppCommandIds.FindInFile, "页内查找代码", "代码查看", "Primary+F", "Primary+F"),
        new(AppCommandIds.GoToDefinition, "跳转到符号定义", "代码查看", "F12", "F12"),
        new(AppCommandIds.AddReviewComment, "添加行内 Review 批注", "代码查看", "Primary+Shift+C", "Primary+Shift+C"),
        new(AppCommandIds.QuickOpen, "全局快速搜索文件 / @符号", "导航", "Primary+P", "Primary+P"),
        new(AppCommandIds.ToggleSidebar, "折叠 / 展开左侧边栏", "窗口与 Git", "Primary+B", "Primary+B"),
        new(AppCommandIds.RefreshRepo, "刷新仓库状态", "窗口与 Git", "F5", "F5"),
        new(AppCommandIds.OpenSettings, "打开设置（含快捷键）", "窗口与 Git", "Primary+Comma", "Primary+Comma"),
        new(AppCommandIds.CloseTab, "关闭当前代码标签页", "窗口与 Git", "Primary+W", "Primary+W")
    ];

    private readonly AppPaths _paths;
    private readonly Dictionary<string, string> _overrides = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public event EventHandler? BindingsChanged;

    public KeybindingStore(AppPaths paths)
    {
        _paths = paths;
        LoadOverrides();
    }

    public IReadOnlyList<KeybindingDefinition> GetAll()
    {
        lock (_sync)
        {
            var result = new List<KeybindingDefinition>(DefaultDefinitions.Count);
            foreach (var def in DefaultDefinitions)
            {
                var current = _overrides.TryGetValue(def.CommandId, out var custom)
                    ? custom
                    : def.DefaultGesture;
                result.Add(def with { CurrentGesture = current });
            }

            return result;
        }
    }

    public string GetGesture(string commandId)
    {
        lock (_sync)
        {
            if (_overrides.TryGetValue(commandId, out var custom))
            {
                return custom;
            }

            foreach (var def in DefaultDefinitions)
            {
                if (string.Equals(def.CommandId, commandId, StringComparison.Ordinal))
                {
                    return def.DefaultGesture;
                }
            }

            return string.Empty;
        }
    }

    public string? ResolveCommand(string normalizedGesture)
    {
        var canonical = NormalizeGesture(normalizedGesture);
        if (string.IsNullOrEmpty(canonical))
        {
            return null;
        }

        lock (_sync)
        {
            foreach (var def in GetAllUnsafe())
            {
                if (string.Equals(def.CurrentGesture, canonical, StringComparison.OrdinalIgnoreCase))
                {
                    return def.CommandId;
                }
            }

            return null;
        }
    }

    public KeybindingDefinition? FindConflict(string commandId, string normalizedGesture)
    {
        var canonical = NormalizeGesture(normalizedGesture);
        if (string.IsNullOrEmpty(canonical))
        {
            return null;
        }

        lock (_sync)
        {
            foreach (var def in GetAllUnsafe())
            {
                if (!string.Equals(def.CommandId, commandId, StringComparison.Ordinal) &&
                    string.Equals(def.CurrentGesture, canonical, StringComparison.OrdinalIgnoreCase))
                {
                    return def;
                }
            }

            return null;
        }
    }

    public void SetBinding(string commandId, string normalizedGesture, bool clearConflict = false)
    {
        var canonical = NormalizeGesture(normalizedGesture);
        lock (_sync)
        {
            var targetDef = DefaultDefinitions.FirstOrDefault(d => d.CommandId == commandId)
                ?? throw new ArgumentException($"未知命令 ID: {commandId}", nameof(commandId));

            if (clearConflict && !string.IsNullOrEmpty(canonical))
            {
                foreach (var def in GetAllUnsafe())
                {
                    if (!string.Equals(def.CommandId, commandId, StringComparison.Ordinal) &&
                        string.Equals(def.CurrentGesture, canonical, StringComparison.OrdinalIgnoreCase))
                    {
                        _overrides[def.CommandId] = string.Empty;
                    }
                }
            }

            if (string.Equals(canonical, targetDef.DefaultGesture, StringComparison.OrdinalIgnoreCase))
            {
                _overrides.Remove(commandId);
            }
            else
            {
                _overrides[commandId] = canonical;
            }

            SaveOverridesUnsafe();
        }

        BindingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ResetBinding(string commandId)
    {
        lock (_sync)
        {
            if (_overrides.Remove(commandId))
            {
                SaveOverridesUnsafe();
            }
        }

        BindingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ResetAll()
    {
        lock (_sync)
        {
            if (_overrides.Count > 0)
            {
                _overrides.Clear();
                SaveOverridesUnsafe();
            }
        }

        BindingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public string FormatForDisplay(string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return "未绑定";
        }

        var isMac = OperatingSystem.IsMacOS();
        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i] switch
            {
                "Primary" => isMac ? "Cmd" : "Ctrl",
                "Comma" => ",",
                "Period" => ".",
                "Left" => "←",
                "Right" => "→",
                "Up" => "↑",
                "Down" => "↓",
                _ => parts[i]
            };
        }

        return string.Join(" + ", parts);
    }

    public static string NormalizeGesture(string? rawGesture)
    {
        if (string.IsNullOrWhiteSpace(rawGesture))
        {
            return string.Empty;
        }

        var isMac = OperatingSystem.IsMacOS();
        var hasPrimary = false;
        var hasCtrl = false;
        var hasAlt = false;
        var hasShift = false;
        var hasMeta = false;
        string? mainKey = null;

        var parts = rawGesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawPart in parts)
        {
            var token = rawPart.Trim();
            if (token.Equals("Primary", StringComparison.OrdinalIgnoreCase))
            {
                hasPrimary = true;
            }
            else if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                if (!isMac)
                {
                    hasPrimary = true;
                }
                else
                {
                    hasCtrl = true;
                }
            }
            else if (token.Equals("Cmd", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Command", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Win", StringComparison.OrdinalIgnoreCase))
            {
                if (isMac)
                {
                    hasPrimary = true;
                }
                else
                {
                    hasMeta = true;
                }
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Option", StringComparison.OrdinalIgnoreCase))
            {
                hasAlt = true;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                hasShift = true;
            }
            else
            {
                mainKey = NormalizeKeyName(token);
            }
        }

        if (string.IsNullOrEmpty(mainKey))
        {
            return string.Empty;
        }

        var ordered = new List<string>(6);
        if (hasPrimary) ordered.Add("Primary");
        if (hasCtrl) ordered.Add("Ctrl");
        if (hasAlt) ordered.Add("Alt");
        if (hasShift) ordered.Add("Shift");
        if (hasMeta) ordered.Add("Meta");
        ordered.Add(mainKey);
        return string.Join('+', ordered);
    }

    private static string NormalizeKeyName(string key) => key.ToUpperInvariant() switch
    {
        "OEMCOMMA" or "COMMA" or "," => "Comma",
        "OEMPERIOD" or "PERIOD" or "." => "Period",
        "OEMMINUS" or "MINUS" or "-" => "Minus",
        "OEMPLUS" or "PLUS" or "=" => "Plus",
        "D0" or "0" => "0",
        "D1" or "1" => "1",
        "D2" or "2" => "2",
        "D3" or "3" => "3",
        "D4" or "4" => "4",
        "D5" or "5" => "5",
        "D6" or "6" => "6",
        "D7" or "7" => "7",
        "D8" or "8" => "8",
        "D9" or "9" => "9",
        "LEFT" => "Left",
        "RIGHT" => "Right",
        "UP" => "Up",
        "DOWN" => "Down",
        "RETURN" or "ENTER" => "Enter",
        "SPACE" => "Space",
        "TAB" => "Tab",
        _ when key.Length == 1 => key.ToUpperInvariant(),
        _ when key.StartsWith('F') || key.StartsWith('f') => key.ToUpperInvariant(),
        _ => char.ToUpperInvariant(key[0]) + key[1..]
    };

    private IReadOnlyList<KeybindingDefinition> GetAllUnsafe()
    {
        var result = new List<KeybindingDefinition>(DefaultDefinitions.Count);
        foreach (var def in DefaultDefinitions)
        {
            var current = _overrides.TryGetValue(def.CommandId, out var custom)
                ? custom
                : def.DefaultGesture;
            result.Add(def with { CurrentGesture = current });
        }

        return result;
    }

    private void LoadOverrides()
    {
        lock (_sync)
        {
            _overrides.Clear();
            if (!File.Exists(_paths.KeybindingsPath))
            {
                return;
            }

            try
            {
                var json = File.ReadAllText(_paths.KeybindingsPath);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (loaded is null)
                {
                    return;
                }

                foreach (var (cmd, gesture) in loaded)
                {
                    _overrides[cmd] = NormalizeGesture(gesture);
                }
            }
            catch
            {
                // 配置文件损坏时优雅回退到默认键位
                _overrides.Clear();
            }
        }
    }

    private void SaveOverridesUnsafe()
    {
        _paths.EnsureDirectoryExists();
        var json = JsonSerializer.Serialize(_overrides, JsonOptions);
        File.WriteAllText(_paths.KeybindingsPath, json);
    }
}
