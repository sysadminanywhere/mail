using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class AttachmentPreviewWindow : Window
{
    private Bitmap? _bitmap;
    private readonly string _file = "";
    private int _page;
    private double _zoom = 1;
    private bool _closed;

    public AttachmentPreviewWindow() => InitializeComponent();

    public AttachmentPreviewWindow(string file, string name) : this()
    {
        _file = file;
        Title = name;
        if (AttachmentPreview.SupportsText(name))
        {
            Tools.IsVisible = false;
            Opened += async (_, _) => await LoadTextAsync();
        }
        else
        {
            Opened += async (_, _) => await LoadPageAsync(0);
            Viewport.SizeChanged += (_, _) => ResizePicture();
        }

        Closed += (_, _) =>
        {
            _closed = true;
            Picture.Source = null;
            TextPreview.Text = string.Empty;
            _bitmap?.Dispose();
            _bitmap = null;
        };
    }

    private async Task LoadTextAsync()
    {
        if (_closed) return;
        Status.IsVisible = true;
        Status.Text = LocalizationService.Instance["PreviewLoading"];
        TextPreview.IsVisible = false;
        try
        {
            var name = Title!;
            var result = await Task.Run(() => AttachmentPreview.ReadText(_file, name));
            if (_closed) return;
            if (result.Truncated)
            {
                Notice.Text = LocalizationService.Instance.Format(
                    "PreviewTruncated", FileSizeFormatter.Format(AttachmentPreview.MaxTextPreviewBytes));
                Notice.IsVisible = true;
            }

            TextPreview.Text = result.Text;
            TextPreview.IsVisible = true;
            Status.IsVisible = false;
        }
        catch (Exception)
        {
            if (!_closed)
                Status.Text = LocalizationService.Instance["PreviewFailed"];
        }
    }

    private async Task LoadPageAsync(int page)
    {
        if (_closed) return;
        Tools.IsEnabled = false;
        Status.IsVisible = true;
        Status.Text = LocalizationService.Instance["PreviewLoading"];
        Picture.IsVisible = false;
        try
        {
            var name = Title!;
            var result = await Task.Run(() => AttachmentPreview.Render(_file, name, page));
            if (_closed) return;
            using var stream = new MemoryStream(result.Png);
            var next = new Bitmap(stream);
            Picture.Source = next;
            _bitmap?.Dispose();
            _bitmap = next;
            _page = page;
            Pages.IsVisible = result.Count > 1;
            PageNumber.Text = $"{page + 1} / {result.Count}";
            Previous.IsEnabled = page > 0;
            Next.IsEnabled = page + 1 < result.Count;
            Status.IsVisible = false;
            Picture.IsVisible = true;
            Viewport.Offset = default;
            ResizePicture();
        }
        catch (Exception)
        {
            if (!_closed)
                Status.Text = LocalizationService.Instance["PreviewFailed"];
        }
        finally
        {
            if (!_closed) Tools.IsEnabled = _bitmap is not null;
        }
    }

    private void ResizePicture()
    {
        if (_bitmap is null) return;
        var size = _bitmap.PixelSize;
        var scale = Math.Min(Viewport.Bounds.Width / size.Width, Viewport.Bounds.Height / size.Height) * _zoom;
        Picture.Width = size.Width * scale;
        Picture.Height = size.Height * scale;
        Minus.IsEnabled = _zoom > 0.5;
        Plus.IsEnabled = _zoom < 4;
    }

    private void ZoomIn(object? sender, RoutedEventArgs e) { _zoom = Math.Min(4, _zoom * 1.25); ResizePicture(); }
    private void ZoomOut(object? sender, RoutedEventArgs e) { _zoom = Math.Max(0.5, _zoom / 1.25); ResizePicture(); }
    private void Fit(object? sender, RoutedEventArgs e) { _zoom = 1; ResizePicture(); }
    private async void PreviousPage(object? sender, RoutedEventArgs e) => await LoadPageAsync(_page - 1);
    private async void NextPage(object? sender, RoutedEventArgs e) => await LoadPageAsync(_page + 1);
    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else base.OnKeyDown(e);
    }
}
