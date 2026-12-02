using Avalonia;
using Avalonia.Win32;

namespace AiUsageHud.App;

internal static class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any SynchronizationContext-
    // reliant code before AppMain is called: things aren't initialized yet and stuff might break.
    [STAThread]
    public static void Main(string[] args) =>
        BuildApp().StartWithClassicDesktopLifetime(args);

    // Avalonia configuration, don't remove; also used by the visual designer.
    public static AppBuilder BuildApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

        // A HUD that is hidden 99% of the time does not need a GPU context: ANGLE/D3D11 keeps
        // tens of MB of driver memory resident for the life of the process. The software
        // rasteriser has no such floor. Set AIHUD_RENDERING=gpu to opt back in.
        if (OperatingSystem.IsWindows()
            && !string.Equals(Environment.GetEnvironmentVariable("AIHUD_RENDERING"), "gpu",
                StringComparison.OrdinalIgnoreCase))
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
            });
        }

        return builder;
    }
}
