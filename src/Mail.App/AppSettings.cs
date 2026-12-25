using System.Globalization;
using System.IO;
using System.Text.Json;
using Mail.Core;

namespace Mail.App;

public sealed class AppSettings
{
    private static AppSettings? _current;

    public static AppSettings Current => _current ??= Load();

    #region Appearance (Внешний вид)

    /// <summary>Язык интерфейса (ru или en)</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Тема оформления (System/Light/Dark)</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Компактный режим без превью сообщений</summary>
    public bool CompactList { get; set; }

    /// <summary>Коэффициент масштабирования чтения (100 = 100%)</summary>
    public int ReadingZoom { get; set; } = 100;

    #endregion

    #region Layout (Интерфейс расстановки)

    /// <summary>Группировать беседы в унифицированный ящик</summary>
    public bool GroupConversations { get; set; } = true;

    /// <summary>Порядок сортировки сообщений</summary>
    public MessageSortOrder MessageSort { get; set; }

    /// <summary>Показывать уведомления о новых письмах</summary>
    public bool NotificationsEnabled { get; set; } = true;

    /// <summary>Очередь отправки (п repeats failed messages when network is available)</summary>
    public bool UseOutboxQueue { get; set; }

    #endregion

    #region Window (Окно)

    /// <summary>Ширина окна</summary>
    public double WindowWidth { get; set; }

    /// <summary>Высота окна</summary>
    public double WindowHeight { get; set; }

    /// <summary>Левое положение окна (null = не запоминать)</summary>
    public int? WindowLeft { get; set; }

    /// <summary>Верхнее положение окна (null = не запоминать)</summary>
    public int? WindowTop { get; set; }

    /// <summary>Размечено ли окно как максимальное</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>Ширина панели папок</summary>
    public double FolderPaneWidth { get; set; }

    /// <summary>Ширина панели сообщений</summary>
    public double MessagePaneWidth { get; set; }

    #endregion

    #region Accounts (Учетные записи)

    /// <summary>Идентификаторы свернутых аккаунтов</summary>
    public HashSet<Guid> CollapsedAccountIds { get; set; } = [];

    #endregion

    #region Remote Images (Изображения с удаленных серверов)

    /// <summary>Список доверенных отправителей изображений (с игнорированием регистра)</summary>
    public HashSet<string> RemoteImageSenders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    #endregion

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
