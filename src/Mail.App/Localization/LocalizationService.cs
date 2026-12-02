using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace Mail.App.Localization;

public sealed class LocalizationService : INotifyPropertyChanged
{
    private static readonly ResourceManager Resources = new(
        "Mail.App.Resources.Strings",
        typeof(LocalizationService).Assembly);

    private CultureInfo _culture = CultureInfo.CurrentUICulture;

    private LocalizationService()
    {
    }

    public static LocalizationService Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public CultureInfo Culture => _culture;

    public string this[string key] => Resources.GetString(key, _culture) ?? key;

    public string LanguageCode => _culture.TwoLetterISOLanguageName;

    public string LanguageLabel => LanguageCode.ToUpperInvariant();

    public void SetLanguage(string languageCode, bool persist = true)
    {
        var normalized = string.Equals(languageCode, "ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";
        var culture = CultureInfo.GetCultureInfo(normalized == "ru" ? "ru-RU" : "en-US");

        _culture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;

        if (persist)
        {
            AppSettings.Current.Language = normalized;
            AppSettings.Save();
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageLabel)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public string ToggleLanguage()
    {
        SetLanguage(LanguageCode == "ru" ? "en" : "ru");
        return LanguageCode;
    }

    public string Format(string key, params object[] args) =>
        string.Format(_culture, this[key], args);
}
