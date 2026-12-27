using System.Text.Json;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.Storage;

public sealed class KeybindingStore : IKeybindingService
{
    private sealed record KeybindingTemplate(
        string CommandId,
        string NameKey,
        string CategoryKey,
        string DefaultGesture);

    private static readonly StorageJsonContext JsonContext = new(new JsonSerializerOptions { WriteIndented = true });

    private static readonly IReadOnlyList<KeybindingTemplate> DefaultTemplates =
    [
        new(AppCommandIds.ViewSource, "Keybinding_CmdViewSource", "Keybinding_CatViewSwitch", "Primary+1"),
        new(AppCommandIds.ViewDiff, "Keybinding_CmdViewDiff", "Keybinding_CatViewSwitch", "Primary+2"),
        new(AppCommandIds.ViewBlame, "Keybinding_CmdViewBlame", "Keybinding_CatViewSwitch", "Primary+3"),
        new(AppCommandIds.ToggleDiffLayout, "Keybinding_CmdToggleDiffLayout", "Keybinding_CatDiff", "Primary+Shift+D"),
        new(AppCommandIds.ToggleWhitespace, "Keybinding_CmdToggleWhitespace", "Keybinding_CatDiff", "Primary+Shift+W"),
        new(AppCommandIds.NextHunk, "Keybinding_CmdNextHunk", "Keybinding_CatDiff", "Alt+Down"),
        new(AppCommandIds.PrevHunk, "Keybinding_CmdPrevHunk", "Keybinding_CatDiff", "Alt+Up"),
        new(AppCommandIds.JumpDiffToSource, "Keybinding_CmdJumpDiffToSource", "Keybinding_CatDiff", "Primary+G"),
        new(AppCommandIds.NavigateBack, "Keybinding_CmdNavigateBack", "Keybinding_CatNavigation", "Alt+Left"),
        new(AppCommandIds.NavigateForward, "Keybinding_CmdNavigateForward", "Keybinding_CatNavigation", "Alt+Right"),
        new(AppCommandIds.FindInFile, "Keybinding_CmdFindInFile", "Keybinding_CatCodeView", "Primary+F"),
        new(AppCommandIds.GoToDefinition, "Keybinding_CmdGoToDefinition", "Keybinding_CatCodeView", "F12"),
        new(AppCommandIds.AddReviewComment, "Keybinding_CmdAddReviewComment", "Keybinding_CatCodeView", "Primary+Shift+C"),
        new(AppCommandIds.QuickOpen, "Keybinding_CmdQuickOpen", "Keybinding_CatNavigation", "Primary+P"),
        new(AppCommandIds.ToggleSidebar, "Keybinding_CmdToggleSidebar", "Keybinding_CatWindowGit", "Primary+B"),
        new(AppCommandIds.RefreshRepo, "Keybinding_CmdRefreshRepo", "Keybinding_CatWindowGit", "F5"),
        new(AppCommandIds.OpenSettings, "Keybinding_CmdOpenSettings", "Keybinding_CatWindowGit", "Primary+Comma"),
        new(AppCommandIds.CloseTab, "Keybinding_CmdCloseTab", "Keybinding_CatWindowGit", "Primary+W"),
        new(AppCommandIds.CloseOtherTabs, "Keybinding_CmdCloseOtherTabs", "Keybinding_CatWindowGit", "Primary+Alt+W"),
        new(AppCommandIds.CloseTabsToLeft, "Keybinding_CmdCloseTabsToLeft", "Keybinding_CatWindowGit", string.Empty),
        new(AppCommandIds.CloseTabsToRight, "Keybinding_CmdCloseTabsToRight", "Keybinding_CatWindowGit", string.Empty),
        new(AppCommandIds.CloseAllTabs, "Keybinding_CmdCloseAllTabs", "Keybinding_CatWindowGit", "Primary+Alt+Shift+W"),
        new(AppCommandIds.RecentTab, "Keybinding_CmdRecentTab", "Keybinding_CatNavigation", NormalizeGesture("Ctrl+Tab")),
        new(AppCommandIds.ReverseRecentTab, "Keybinding_CmdReverseRecentTab", "Keybinding_CatNavigation", NormalizeGesture("Ctrl+Shift+Tab")),
        new(AppCommandIds.PreviousTab, "Keybinding_CmdPreviousTab", "Keybinding_CatNavigation", NormalizeGesture("Primary+PageUp")),
        new(AppCommandIds.NextTab, "Keybinding_CmdNextTab", "Keybinding_CatNavigation", NormalizeGesture("Primary+PageDown")),
        new(AppCommandIds.PinTab, "Keybinding_CmdPinTab", "Keybinding_CatNavigation", NormalizeGesture("Primary+Shift+Enter")),
        new(AppCommandIds.NextUnreviewed, "Keybinding_CmdNextUnreviewed", "Keybinding_CatNavigation", NormalizeGesture("Alt+N")),
        new(AppCommandIds.ToggleProjectMap, "Keybinding_CmdToggleProjectMap", "Keybinding_CatNavigation", NormalizeGesture("Primary+M")),
        new(AppCommandIds.LocateInProjectTree, "Keybinding_CmdLocateInProjectTree", "Keybinding_CatNavigation", NormalizeGesture("Primary+Shift+E")),
        new(AppCommandIds.ToggleRelationsDrawer, "Keybinding_CmdToggleRelationsDrawer", "Keybinding_CatNavigation", NormalizeGesture("Primary+Shift+R"))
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
            return GetAllUnsafe();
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

            foreach (var tpl in DefaultTemplates)
            {
                if (string.Equals(tpl.CommandId, commandId, StringComparison.Ordinal))
                {
                    return tpl.DefaultGesture;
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
            var targetDef = DefaultTemplates.FirstOrDefault(d => d.CommandId == commandId)
                ?? throw new ArgumentException(AppLocalization.Format("Error_UnknownCommandId", commandId), nameof(commandId));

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
            return AppLocalization.GetString("Keybinding_Unbound");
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
        "PAGEUP" or "PRIOR" => "PageUp",
        "PAGEDOWN" or "NEXT" => "PageDown",
        _ when key.Length == 1 => key.ToUpperInvariant(),
        _ when key.StartsWith('F') || key.StartsWith('f') => key.ToUpperInvariant(),
        _ => char.ToUpperInvariant(key[0]) + key[1..]
    };

    private IReadOnlyList<KeybindingDefinition> GetAllUnsafe()
    {
        var result = new List<KeybindingDefinition>(DefaultTemplates.Count);
        foreach (var tpl in DefaultTemplates)
        {
            var current = _overrides.TryGetValue(tpl.CommandId, out var custom)
                ? custom
                : tpl.DefaultGesture;
            result.Add(new KeybindingDefinition(
                tpl.CommandId,
                AppLocalization.GetString(tpl.NameKey),
                AppLocalization.GetString(tpl.CategoryKey),
                tpl.DefaultGesture,
                current));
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
                var loaded = JsonSerializer.Deserialize(json, JsonContext.Keybindings);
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
        var json = JsonSerializer.Serialize(_overrides, JsonContext.Keybindings);
        File.WriteAllText(_paths.KeybindingsPath, json);
    }
}
