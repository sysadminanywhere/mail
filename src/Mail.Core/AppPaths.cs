namespace Mail.Core;

public static class AppPaths
{
    public static string DataDirectory { get; } = GetDataDirectory();

    public static string DatabasePath => Path.Combine(DataDirectory, "mail.db");
    public static string SecretsPath => Path.Combine(DataDirectory, "secrets.dat");
    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    public static string WebViewDataDirectory => Path.Combine(DataDirectory, "WebView2");
    public static string AttachmentsDirectory => Path.Combine(DataDirectory, "Attachments");
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    public static void EnsureCreated() => Directory.CreateDirectory(DataDirectory);

    private static string GetDataDirectory()
    {
        if (Environment.GetEnvironmentVariable("MAILAPP_DATA_DIRECTORY") is { Length: > 0 } directory)
            return Path.GetFullPath(directory);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsMacOS())
            localData = Path.Combine(home, "Library", "Application Support");
        if (OperatingSystem.IsLinux())
        {
            var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            localData = !string.IsNullOrEmpty(xdgData) && Path.IsPathFullyQualified(xdgData)
                ? xdgData
                : Path.Combine(home, ".local", "share");
        }

        return Path.Combine(localData, "MailApp");
    }
}
