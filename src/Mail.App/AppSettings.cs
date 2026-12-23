using System.Globalization;
using System.IO;
using System.Text.Json;
using Mail.Core;

namespace Mail.App;

public sealed class AppSettings
{
    private static AppSettings? _current;

    public static AppSettings Current => _current ??= Load();

    public string Language { get; set; } = string.Empty;

    public string Theme { get; set; } = "System";

    public bool CompactList { get; set; }
    public int ReadingZoom { get; set; } = 100;
    public bool GroupConversations { get; set; } = true;
    public bool UseOutboxQueue { get; set; }

    public MessageSortOrder MessageSort { get; set; }

    public HashSet<Guid> CollapsedAccountIds { get; set; } = [];

    public HashSet<string> RemoteImageSenders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static AppSettings Load()
    {
        AppSettings settings;
        try
        {
            if (File.Exists(AppPaths.SettingsPath))
            {
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsPath))
                           ?? new AppSettings();
            }
            else
            {
                settings = new AppSettings();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            settings = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(settings.Language))
        {
            settings.Language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "ru" : "en";
        }

        settings.CollapsedAccountIds ??= [];
        settings.RemoteImageSenders = new HashSet<string>(
            settings.RemoteImageSenders ?? [], StringComparer.OrdinalIgnoreCase);

        _current = settings;
        return settings;
    }

    public static void Save()
    {
        try
        {
            AppPaths.EnsureCreated();
            File.WriteAllText(
                AppPaths.SettingsPath,
                JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException)
        {
            // Settings are not critical; ignore a failed write.
        }
    }
}
