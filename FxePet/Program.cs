using Avalonia;

namespace FxePet;

internal static class Program
{
    // Avalonia configuration; don't remove, also used by the visual designer.
    [STAThread]
    public static void Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG") == "1")
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppContext.BaseDirectory, "fxepet_debug.log"),
                    $"[main] start rid={System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}{Environment.NewLine}");
            }
            catch { }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}

