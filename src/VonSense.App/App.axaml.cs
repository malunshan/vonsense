using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using VonSense.App.Services;
using VonSense.App.ViewModels;
using VonSense.App.Views;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using VonSense.Intelligence.Dependencies;
using VonSense.Storage;

namespace VonSense.App;

public partial class App : Application
{
    internal SqliteStorage? StartupStorage { get; init; }
    internal AppSettings? StartupSettings { get; init; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = new AppPaths();
            var storage = StartupStorage ?? new SqliteStorage(paths);
            var initialSettings = StartupSettings ?? AppSettings.Default;
            WindowBoundsState? initialBounds = null;
            double drawerWidth;

            try
            {
                initialBounds = Task.Run(() => storage.GetWindowBoundsAsync()).GetAwaiter().GetResult();
            }
            catch
            {
                initialBounds = null;
            }

            try
            {
                drawerWidth = Task.Run(() => storage.GetProjectDrawerWidthAsync()).GetAwaiter().GetResult();
            }
            catch
            {
                drawerWidth = WindowBoundsHelper.DefaultProjectDrawerWidth;
            }

            AppLocalization.SetLanguage(initialSettings.Language);

            var keybindings = new KeybindingStore(paths);
            var git = new GitService();
            var symbols = new HybridSymbolService(git);
            var projectMap = new DependencyExtractionPipeline(git);
            var syntax = new SyntaxHighlightService();

            var mainVm = new MainWindowViewModel(git, storage, keybindings, symbols, projectMap);
            mainVm.ApplySettings(initialSettings);
            var mainWindow = new MainWindow(mainVm, keybindings, storage, syntax, initialBounds, drawerWidth);
            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += (_, _) =>
            {
                projectMap.Dispose();
                symbols.Dispose();
            };

            mainWindow.Opened += async (_, _) =>
            {
                await mainVm.InitializeAsync(Program.InitialRepositoryArgs, StartupSettings);
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
