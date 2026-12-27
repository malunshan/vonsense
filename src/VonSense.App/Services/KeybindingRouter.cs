using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VonSense.Core.Interfaces;
using VonSense.Storage;

namespace VonSense.App.Services;

/// <summary>
/// 窗口隧道级动态快捷键路由器：支持实时修改快捷键并立即生效，同时自动规避文本输入冲突。
/// </summary>
public sealed class KeybindingRouter : IDisposable
{
    private readonly Window _window;
    private readonly IKeybindingService _keybindingService;
    private readonly Dictionary<string, Func<Task>> _handlers = new(StringComparer.Ordinal);
    private Dictionary<string, string> _gestureToCommand = new(StringComparer.OrdinalIgnoreCase);

    public bool IsSuspended { get; set; }
    public Func<string, bool>? CommandFilter { get; set; }
    public event Action? CycleEnded;

    public KeybindingRouter(Window window, IKeybindingService keybindingService)
    {
        _window = window;
        _keybindingService = keybindingService;

        RebuildLookup();
        _keybindingService.BindingsChanged += OnBindingsChanged;
        _window.AddHandler(InputElement.KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        _window.AddHandler(InputElement.KeyUpEvent, OnPreviewKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        _window.Deactivated += OnDeactivated;
    }

    public void Register(string commandId, Action handler)
    {
        _handlers[commandId] = () =>
        {
            handler();
            return Task.CompletedTask;
        };
    }

    public void RegisterAsync(string commandId, Func<Task> handler)
    {
        _handlers[commandId] = handler;
    }

    public static string FormatKeyEventToCanonical(Key key, KeyModifiers modifiers)
    {
        if (IsModifierOnlyKey(key))
        {
            return string.Empty;
        }

        var parts = new List<string>(5);
        var isMac = OperatingSystem.IsMacOS();

        if (isMac)
        {
            if (modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Primary");
            if (modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        }
        else
        {
            if (modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Primary");
            if (modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Meta");
        }

        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");

        var keyToken = key switch
        {
            Key.OemComma => "Comma",
            Key.OemPeriod => "Period",
            Key.OemMinus => "Minus",
            Key.OemPlus => "Plus",
            Key.D0 or Key.NumPad0 => "0",
            Key.D1 or Key.NumPad1 => "1",
            Key.D2 or Key.NumPad2 => "2",
            Key.D3 or Key.NumPad3 => "3",
            Key.D4 or Key.NumPad4 => "4",
            Key.D5 or Key.NumPad5 => "5",
            Key.D6 or Key.NumPad6 => "6",
            Key.D7 or Key.NumPad7 => "7",
            Key.D8 or Key.NumPad8 => "8",
            Key.D9 or Key.NumPad9 => "9",
            Key.Return => "Enter",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            _ => key.ToString()
        };

        parts.Add(keyToken);
        return KeybindingStore.NormalizeGesture(string.Join('+', parts));
    }

    public static bool IsModifierOnlyKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;

    private void RebuildLookup()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in _keybindingService.GetAll())
        {
            if (!string.IsNullOrWhiteSpace(def.CurrentGesture))
            {
                map.TryAdd(def.CurrentGesture, def.CommandId);
            }
        }

        _gestureToCommand = map;
    }

    private void OnBindingsChanged(object? sender, EventArgs e)
    {
        RebuildLookup();
    }

    private async void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsSuspended || e.Handled)
        {
            return;
        }

        var canonical = FormatKeyEventToCanonical(e.Key, e.KeyModifiers);
        if (string.IsNullOrEmpty(canonical) || !_gestureToCommand.TryGetValue(canonical, out var commandId))
        {
            return;
        }

        if (IsFocusedTextInput(e.Source) && ShouldYieldToTextInput(e.Key, e.KeyModifiers, canonical))
        {
            return;
        }

        if (CommandFilter is not null && !CommandFilter(commandId))
        {
            return;
        }

        if (_handlers.TryGetValue(commandId, out var handler))
        {
            e.Handled = true;
            await handler();
        }
    }

    private static bool IsFocusedTextInput(object? source)
    {
        return source is TextBox;
    }

    private static bool ShouldYieldToTextInput(Key key, KeyModifiers modifiers, string canonical)
    {
        // 文本框内保留标准输入、剪切板、全选与撤销重做，不抢占单键与 Shift 组合
        var hasCtrlOrMeta = modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta);
        var hasAlt = modifiers.HasFlag(KeyModifiers.Alt);

        if (!hasCtrlOrMeta && !hasAlt && !(key >= Key.F1 && key <= Key.F12))
        {
            return true;
        }

        return canonical is "Primary+C" or "Primary+V" or "Primary+X" or "Primary+A" or "Primary+Z" or "Primary+Y";
    }

    public void Dispose()
    {
        _keybindingService.BindingsChanged -= OnBindingsChanged;
        _window.RemoveHandler(InputElement.KeyDownEvent, OnPreviewKeyDown);
        _window.RemoveHandler(InputElement.KeyUpEvent, OnPreviewKeyUp);
        _window.Deactivated -= OnDeactivated;
    }

    private void OnPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LWin or Key.RWin or Key.LeftAlt or Key.RightAlt ||
            e.KeyModifiers == KeyModifiers.None) CycleEnded?.Invoke();
    }

    private void OnDeactivated(object? sender, EventArgs e) => CycleEnded?.Invoke();
}
