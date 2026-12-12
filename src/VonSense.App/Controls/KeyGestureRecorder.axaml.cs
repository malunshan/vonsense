using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using VonSense.App.Services;
using VonSense.Core.Localization;

namespace VonSense.App.Controls;

public partial class KeyGestureRecorder : UserControl
{
    public static readonly StyledProperty<string> DisplayGestureProperty =
        AvaloniaProperty.Register<KeyGestureRecorder, string>(nameof(DisplayGesture), string.Empty);

    private bool _isRecording;

    public KeyGestureRecorder()
    {
        InitializeComponent();
        CaptureButton.AddHandler(KeyDownEvent, OnRecorderKeyDown, RoutingStrategies.Tunnel);
        CaptureButton.LostFocus += OnRecorderLostFocus;
        UpdateVisual();
    }

    public string DisplayGesture
    {
        get => GetValue(DisplayGestureProperty);
        set => SetValue(DisplayGestureProperty, value);
    }

    public event EventHandler<string>? GestureRecorded;
    public event EventHandler<bool>? RecordingStateChanged;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DisplayGestureProperty && !_isRecording)
        {
            UpdateVisual();
        }
    }

    private void OnCaptureButtonClick(object? sender, RoutedEventArgs e)
    {
        SetRecording(!_isRecording);
    }

    private void OnRecorderLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_isRecording)
        {
            SetRecording(false);
        }
    }

    private void OnRecorderKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_isRecording)
        {
            return;
        }

        e.Handled = true;

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            SetRecording(false);
            return;
        }

        if (e.Key == Key.Back && e.KeyModifiers == KeyModifiers.None)
        {
            SetRecording(false);
            GestureRecorded?.Invoke(this, string.Empty);
            return;
        }

        if (KeybindingRouter.IsModifierOnlyKey(e.Key))
        {
            return;
        }

        var canonical = KeybindingRouter.FormatKeyEventToCanonical(e.Key, e.KeyModifiers);
        if (string.IsNullOrEmpty(canonical))
        {
            return;
        }

        SetRecording(false);
        GestureRecorded?.Invoke(this, canonical);
    }

    private void SetRecording(bool recording)
    {
        if (_isRecording == recording)
        {
            return;
        }

        _isRecording = recording;
        RecordingStateChanged?.Invoke(this, recording);
        UpdateVisual();
        if (recording)
        {
            CaptureButton.Focus();
        }
    }

    private void UpdateVisual()
    {
        if (_isRecording)
        {
            DisplayText.Text = AppLocalization.GetString("Keybinding_PressNewShortcut");
            CaptureButton.BorderBrush = this.FindResource("AccentBrush") as IBrush ?? Brushes.DodgerBlue;
        }
        else
        {
            DisplayText.Text = string.IsNullOrWhiteSpace(DisplayGesture)
                ? AppLocalization.GetString("Keybinding_Unbound")
                : DisplayGesture;
            CaptureButton.BorderBrush = this.FindResource("BorderSubtle") as IBrush ?? Brushes.Gray;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        AppLocalization.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => UpdateVisual();
}
