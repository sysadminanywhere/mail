using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.Localization;

namespace Mail.App.Views;

public sealed record ShortcutRow(string Keys, string Action);

public sealed record ShortcutGroup(string Title, IReadOnlyList<ShortcutRow> Items);

public partial class ShortcutsWindow : Window
{
    public ShortcutsWindow()
    {
        InitializeComponent();
        Rebuild();
        Closed += (_, _) => LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Rebuild();

    private void Rebuild()
    {
        var loc = LocalizationService.Instance;
        loc.LanguageChanged -= OnLanguageChanged;
        loc.LanguageChanged += OnLanguageChanged;

        var command = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
        var delete = OperatingSystem.IsMacOS() ? "⌦" : "Delete";
        var groups = new List<ShortcutGroup>
        {
            new(loc["ShortcutsMessageActions"],
            [
                new("J", loc["ReadNewerMessage"]),
                new("K", loc["ReadOlderMessage"]),
                new("V", loc["ShortcutsToggleRead"]),
                new("R", loc["Reply"]),
                new("A", loc["ReplyAll"]),
                new("F", loc["Forward"]),
                new("S", loc["ShortcutsFlag"]),
                new("E", loc["ArchiveMessage"]),
                new($"{command}+M", loc["MoveMessage"]),
                new(delete, loc["Delete"]),
                new($"{command}+Z", loc["ShortcutsUndo"]),
            ]),
            new(loc["ShortcutsNavigation"],
            [
                new($"/  ·  {command}+F", loc["Search"]),
                new("F5", loc["Refresh"]),
                new("?", loc["ShortcutsTitle"]),
                new($"{command}++", loc["ShortcutsZoomIn"]),
                new($"{command}+-", loc["ShortcutsZoomOut"]),
                new($"{command}+0", loc["ShortcutsZoomReset"]),
            ]),
            new(loc["ShortcutsSelection"],
            [
                new($"{command}+A", loc["BatchAll"]),
                new(delete, loc["ShortcutsDeleteSelected"]),
                new("Esc", loc["ShortcutsCancelSelection"]),
            ]),
            new(loc["ShortcutsComposition"],
            [
                new($"{command}+N", loc["NewMessage"]),
                new($"{command}+Enter", loc["Send"]),
                new($"{command}+S", loc["SaveDraft"]),
            ]),
        };

        GroupsList.ItemsSource = groups;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
