using Wpf.Ui.Appearance;

namespace Mail.App;

public static class ThemeService
{
    public static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;

    public static void Apply(string theme)
    {
        switch (theme)
        {
            case "Dark":
                ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                break;
            case "Light":
                ApplicationThemeManager.Apply(ApplicationTheme.Light);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                break;
        }
    }

    public static string Toggle()
    {
        var next = IsDark ? "Light" : "Dark";
        Apply(next);
        return next;
    }
}
