using Avalonia;
using Avalonia.Styling;

namespace Mail.App;

public static class ThemeService
{
    public static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    public static void Apply(string theme) => Application.Current!.RequestedThemeVariant = theme switch
    {
        "Dark" => ThemeVariant.Dark,
        "Light" => ThemeVariant.Light,
        _ => ThemeVariant.Default,
    };

    public static string Toggle()
    {
        var next = IsDark ? "Light" : "Dark";
        Apply(next);
        return next;
    }
}
