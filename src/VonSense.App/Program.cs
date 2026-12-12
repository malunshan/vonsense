using Avalonia;

namespace VonSense.App;

public static class Program
{
    internal static IReadOnlyList<string> InitialRepositoryArgs { get; private set; } = [];

    [STAThread]
    public static void Main(string[] args)
    {
        InitialRepositoryArgs = args.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
