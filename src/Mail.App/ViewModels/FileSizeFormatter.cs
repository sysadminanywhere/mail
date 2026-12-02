using System.Globalization;

namespace Mail.App.ViewModels;

internal static class FileSizeFormatter
{
    public static string Format(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0:0.#} GB", bytes / (1024d * 1024d * 1024d));
        }

        if (bytes >= 1024L * 1024L)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0:0.#} MB", bytes / (1024d * 1024d));
        }

        if (bytes >= 1024L)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0:0.#} KB", bytes / 1024d);
        }

        return string.Format(CultureInfo.CurrentCulture, "{0} B", bytes);
    }
}
