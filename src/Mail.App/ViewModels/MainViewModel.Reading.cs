using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    private bool compactList;

    [ObservableProperty]
    private int readingZoom = 100;

    [ObservableProperty]
    private string? pendingMoveText;

    private CancellationTokenSource? _pendingMove;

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

    [RelayCommand]
    private void UndoMove() => _pendingMove?.Cancel();

    private async Task<bool> WaitForMoveAsync(int count)
    {
        if (_pendingMove is not null || _disposed) return false;
        using var cancellation = new CancellationTokenSource();
        _pendingMove = cancellation;
        try
        {
            for (var seconds = 5; seconds > 0; seconds--)
            {
                PendingMoveText = LocalizationService.Instance.Format("PendingMove", count, seconds);
                await Task.Delay(1000, cancellation.Token);
            }
            return !cancellation.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            PendingMoveText = null;
            _pendingMove = null;
        }
    }
}
