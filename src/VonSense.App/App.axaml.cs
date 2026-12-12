using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using VonSense.App.Services;
using VonSense.App.ViewModels;
using VonSense.App.Views;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using VonSense.Storage;

namespace VonSense.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = new AppPaths();
            var storage = new SqliteStorage(paths);

            AppSettings initialSettings;
            WindowBoundsState? initialBounds = null;
            try
            {
                initialSettings = Task.Run(() => storage.GetSettingsAsync()).GetAwaiter().GetResult();
            }
            catch
            {
                initialSettings = AppSettings.Default;
            }

            try
            {
                initialBounds = Task.Run(() => storage.GetWindowBoundsAsync()).GetAwaiter().GetResult();
            }
            catch
            {
                initialBounds = null;
            }

            AppLocalization.SetLanguage(initialSettings.Language);

            var keybindings = new KeybindingStore(paths);
            var git = new GitService();
            var symbols = new HybridSymbolService(git);
            var syntax = new SyntaxHighlightService();

            var mainVm = new MainWindowViewModel(git, storage, keybindings, symbols);
            mainVm.ApplySettings(initialSettings);
            var mainWindow = new MainWindow(mainVm, keybindings, storage, syntax, initialBounds);
            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += (_, _) => symbols.Dispose();

            mainWindow.Opened += async (_, _) =>
            {
                await mainVm.InitializeAsync(Program.InitialRepositoryArgs);
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
