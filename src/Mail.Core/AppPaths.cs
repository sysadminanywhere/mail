namespace Mail.Core;

public static class AppPaths
{
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("MAILAPP_DATA_DIRECTORY") is { Length: > 0 } directory
            ? Path.GetFullPath(directory)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailApp");

    public static string DatabasePath => Path.Combine(DataDirectory, "mail.db");

    public static string SecretsPath => Path.Combine(DataDirectory, "secrets.dat");

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static string WebViewDataDirectory => Path.Combine(DataDirectory, "WebView2");

    public static string AttachmentsDirectory => Path.Combine(DataDirectory, "Attachments");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
    }
}
