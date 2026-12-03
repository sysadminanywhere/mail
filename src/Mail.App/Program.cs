using Avalonia;
using Mail.App.Services;

namespace Mail.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
            WindowsMailIndicators.SetProcessIdentity();

        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
