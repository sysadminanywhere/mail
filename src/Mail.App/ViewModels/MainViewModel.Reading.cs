using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    private bool compactList;

    [ObservableProperty]
    private int readingZoom = 100;

    partial void OnCompactListChanged(bool value)
    {
        AppSettings.Current.CompactList = value;
        AppSettings.Save();
    }

    partial void OnReadingZoomChanged(int value)
    {
        AppSettings.Current.ReadingZoom = value;
        AppSettings.Save();
    }

    [RelayCommand]
    private void ZoomIn() => ReadingZoom = Math.Min(200, ReadingZoom + 10);

    [RelayCommand]
    private void ZoomOut() => ReadingZoom = Math.Max(50, ReadingZoom - 10);

    [RelayCommand]
    private void ResetZoom() => ReadingZoom = 100;
}
