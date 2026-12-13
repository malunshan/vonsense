using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VonSense.Core.Localization;
using Avalonia.Interactivity;
using VonSense.App.Controls;
using VonSense.App.Services;
using VonSense.App.ViewModels;

namespace VonSense.App.Views;

public partial class SettingsWindow : Window
{
    private readonly KeybindingRouter? _parentRouter;
    private bool _discardChanges;

    public SettingsWindow()
    {
        InitializeComponent();
        SizeChanged += (_, e) => UpdateNavigation(e.NewSize.Width);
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
        if (sender is Button { DataContext: FontPreset preset } && DataContext is SettingsWindowViewModel vm)
            vm.CodeFontFamily = preset.Family;
    }

    private void UpdateNavigation(double width)
    {
        bool compact = width < 700;
        Navigation.Classes.Set("compactNav", compact);
        Navigation.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        Navigation.Width = compact ? double.NaN : 158;
        NavTitle.IsVisible = !compact;
        Grid.SetRowSpan(Navigation, compact ? 1 : 2);
        Grid.SetColumnSpan(Navigation, compact ? 2 : 1);
        Grid.SetColumn(Page, compact ? 0 : 1);
        Grid.SetColumnSpan(Page, compact ? 2 : 1);
        Page.Margin = compact ? new Thickness(8, 0, 8, 8) : new Thickness(0, 8, 8, 8);
    }

    private void OnDarkClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsWindowViewModel vm) vm.IsLightPreview = false;
    }

    private void OnLightClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsWindowViewModel vm) vm.IsLightPreview = true;
    }

    private async void OnBrowseGitClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLocalization.GetString("Settings_CustomGitPath"),
            AllowMultiple = false
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path && DataContext is SettingsWindowViewModel vm)
            vm.CustomGitPath = path;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_discardChanges || DataContext is not SettingsWindowViewModel vm) return;
        if (vm.IsSaving || vm.HasChanges)
        {
            e.Cancel = true;
            if (!vm.IsSaving) ShowConfirmation(true);
        }
    }

    private void ShowConfirmation(bool show)
    {
        ConfirmBar.IsVisible = show;
        Footer.IsVisible = !show;
        PageBody.IsEnabled = Navigation.IsEnabled = !show;
        if (show) KeepEditing.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        if (ConfirmBar.IsVisible) ShowConfirmation(false);
        else Close();
        e.Handled = true;
    }

    private void OnKeepEditingClick(object? sender, RoutedEventArgs e) => ShowConfirmation(false);
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnDiscardClick(object? sender, RoutedEventArgs e)
    {
        _discardChanges = true;
        Close();
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsWindowViewModel vm) return;
        var close = ReferenceEquals(sender, SaveAndClose);
        ShowConfirmation(false);
        if (await vm.SaveAllAsync())
        {
            if (close) Close();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var input = ColorInputs.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(b => b.DataContext is ColorField { IsInvalid: true });
            input?.Focus();
            input?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    public void ApplySafeBounds(Window? owner)
        => WindowSizingService.ApplyDialogBounds(this, owner, 820, 580, 540, 400);
}
