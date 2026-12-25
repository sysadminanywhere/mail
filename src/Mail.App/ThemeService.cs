using Avalonia;
using Avalonia.Styling;

namespace Mail.App;

public static class ThemeService
{
    public static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    public static void Apply(string theme)
    {
        // Only Light and Dark are valid for RequestedThemeVariant; "System" maps to Default.
        var variant = theme switch
        {
            "Dark" => ThemeVariant.Dark,
            "Light" => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
        Application.Current!.RequestedThemeVariant = variant;
    }

    public static string Toggle()
    {
        var next = IsDark ? "Light" : "Dark";
        Apply(next);
        return next;
    }
}