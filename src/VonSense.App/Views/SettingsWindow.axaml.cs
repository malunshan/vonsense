using Avalonia.Controls;
using Avalonia.Interactivity;
using VonSense.App.Controls;
using VonSense.App.Services;
using VonSense.App.ViewModels;

namespace VonSense.App.Views;

public partial class SettingsWindow : Window
{
    private readonly KeybindingRouter? _parentRouter;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(SettingsWindowViewModel vm, KeybindingRouter? parentRouter) : this()
    {
        DataContext = vm;
        _parentRouter = parentRouter;
        Closed += (_, _) =>
        {
            if (_parentRouter is not null)
            {
                _parentRouter.IsSuspended = false;
            }

            vm.Dispose();
        };
    }

    private void OnRowGestureRecorded(object? sender, string canonicalGesture)
    {
        if (sender is KeyGestureRecorder { DataContext: KeybindingRowViewModel row })
        {
            row.SubmitGesture(canonicalGesture);
        }
    }

    private void OnRecorderStateChanged(object? sender, bool isRecording)
    {
        if (_parentRouter is not null)
        {
            _parentRouter.IsSuspended = isRecording;
        }
    }

    private void OnResetRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: KeybindingRowViewModel row })
        {
            row.RequestReset();
        }
    }

    private void OnFontPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string preset } && DataContext is SettingsWindowViewModel vm)
        {
            vm.SelectFontPresetCommand.Execute(preset);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_parentRouter is not null)
        {
            _parentRouter.IsSuspended = false;
        }

        Close();
    }

    public void ApplySafeBounds(Window? owner)
        => WindowSizingService.ApplyDialogBounds(this, owner, 820, 580, 540, 400);
}
