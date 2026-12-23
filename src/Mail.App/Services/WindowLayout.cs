using Avalonia;

namespace Mail.App.Services;

public static class WindowLayout
{
    public const double MinFolderPaneWidth = 192;
    public const double MaxFolderPaneWidth = 340;
    public const double MinMessagePaneWidth = 290;

    public static bool TryGetWindowSize(
        double width,
        double height,
        double minWidth,
        double minHeight,
        out double restoredWidth,
        out double restoredHeight)
    {
        restoredWidth = width;
        restoredHeight = height;
        return double.IsFinite(width) && double.IsFinite(height) &&
               width >= minWidth && height >= minHeight;
    }

    public static double NormalizeFolderPaneWidth(double value) =>
        double.IsFinite(value) && value > 0
            ? Math.Clamp(value, MinFolderPaneWidth, MaxFolderPaneWidth)
            : 0;

    public static double NormalizeMessagePaneWidth(double value) =>
        double.IsFinite(value) && value > 0
            ? Math.Max(value, MinMessagePaneWidth)
            : 0;

    public static bool IsPositionVisible(
        PixelPoint position,
        PixelSize size,
        IReadOnlyList<PixelRect> workingAreas)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return false;

        foreach (var area in workingAreas)
        {
            if (position.X < area.Right && position.X + size.Width > area.X &&
                position.Y < area.Bottom && position.Y + size.Height > area.Y)
            {
                return true;
            }
        }

        return false;
    }
}
