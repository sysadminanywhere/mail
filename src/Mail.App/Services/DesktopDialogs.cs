using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Mail.App.Localization;

namespace Mail.App.Services;

internal static class DesktopDialogs
{
    public static Window Owner => App.Desktop.Windows.FirstOrDefault(window => window.IsActive) ?? App.MainWindow;

    public static async Task<string[]> OpenFilesAsync(string title)
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
        });
        return files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
    }

    public static async Task<string?> PickFolderAsync(string title)
    {
        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> SaveFileAsync(string title, string name, string? extension = null, string? filterName = null)
    {
        var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = name,
            DefaultExtension = extension,
            ShowOverwritePrompt = true,
            FileTypeChoices = extension is null ? null : [new FilePickerFileType(filterName!) { Patterns = [$"*.{extension}"] }],
        });
        return file?.TryGetLocalPath();
    }

    public static async Task<bool> ConfirmAsync(string message, string title) =>
        await PickActionAsync(Owner, message, title, "Yes", "No") == "Yes";

    public static async Task<bool> OpenFolderAsync(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"")
                {
                    UseShellExecute = true,
                });
                return process is not null;
            }

            return await Owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    public static Task<string?> ShowMessageAsync(string message, string title) =>
        PickActionAsync(Owner, message, title, "Close");

    public static Task<string?> PickActionAsync(Window owner, string message, string title, params string[] actions)
    {
        var loc = LocalizationService.Instance;
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            CanResize = false,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        dialog.Classes.Add("mailDialog");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        foreach (var action in actions)
        {
            var button = new Button { Content = loc[action] };
            button.Classes.Add(action is "Yes" or "SaveDraft" or "Close" ? "primary" : "secondary");
            button.IsCancel = action is "No" or "Cancel" or "Close";
            button.Click += (_, _) => dialog.Close(action);
            buttons.Children.Add(button);
        }

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = title, Classes = { "screenTitle" } },
                new ScrollViewer
                {
                    MaxHeight = 340,
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                },
                buttons,
            },
        };
        return dialog.ShowDialog<string?>(owner);
    }
}
