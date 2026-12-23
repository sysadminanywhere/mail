using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.Core;
using Mail.Infrastructure.Mail;

namespace Mail.App.Controls;

public sealed class HtmlMessageView : Grid
{
    public static readonly StyledProperty<int> ZoomProperty =
        AvaloniaProperty.Register<HtmlMessageView, int>(nameof(Zoom), 100);

    public int Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public static readonly StyledProperty<string?> HtmlProperty =
        AvaloniaProperty.Register<HtmlMessageView, string?>(nameof(Html));

    private readonly NativeWebView _web = new();
    private readonly TextBlock _fallback = new() { Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer _fallbackScroll;
    private DirectoryInfo? _temporaryDirectory;
    private Uri? _localDocument;
    private string? _embeddedDocument;
    private readonly DispatcherTimer _renderDeadline = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _adapterReady;
    private bool _openingLink;

    public HtmlMessageView()
    {
        _fallbackScroll = new ScrollViewer { Content = _fallback, IsVisible = false };
        Children.Add(_web);
        Children.Add(_fallbackScroll);
        if (OperatingSystem.IsWindows())
            _web.AdapterPreference = [WebViewAdapterType.WebView2];

        _web.EnvironmentRequested += (_, args) =>
        {
            switch (args)
            {
                case WindowsWebView2EnvironmentRequestedEventArgs windows:
                    windows.UserDataFolder = AppPaths.WebViewDataDirectory;
                    windows.IsInPrivateModeEnabled = true;
                    break;
                case AppleWKWebViewEnvironmentRequestedEventArgs apple:
                    apple.NonPersistentDataStore = true;
                    break;
                case GtkWebViewEnvironmentRequestedEventArgs gtk:
                    gtk.EphemeralDataManager = true;
                    break;
            }
        };
        _renderDeadline.Tick += (_, _) => ShowFallback();
        _web.AdapterDestroyed += (_, _) => _adapterReady = false;
        _web.AdapterCreated += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _adapterReady = true;
            Render();
        });
        _web.PropertyChanged += (_, args) =>
        {
            if (args.Property == NativeWebView.AdapterInfoProperty &&
                _web.AdapterInfo is DetailedWebViewAdapterInfo { UnavailableReason: not null })
                ShowFallback();
        };
        _web.NavigationStarted += (_, args) =>
        {
            if (args.Request is not { } uri || uri.OriginalString is "about:blank" || uri.OriginalString == _embeddedDocument ||
                _localDocument is { } local && uri.GetLeftPart(UriPartial.Path) == local.AbsoluteUri)
                return;

            args.Cancel = true;
            OfferLink(uri);
        };
        _web.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (args.Request is { } uri)
                OfferLink(uri);
        };
        _web.NavigationCompleted += (_, args) =>
        {
            // Canceled link navigation can complete after the message is already visible.
            if (!_renderDeadline.IsEnabled)
                return;

            if (args.IsSuccess && !string.IsNullOrEmpty(Html))
            {
                _renderDeadline.Stop();
                _fallbackScroll.IsVisible = false;
                _web.IsVisible = true;
            }
            else if (args.Request is null || args.Request == _localDocument || args.Request.OriginalString is "about:blank" || args.Request.OriginalString == _embeddedDocument)
            {
                ShowFallback();
            }
        };
        _web.ProcessTerminated += (_, _) => Dispatcher.UIThread.Post(ShowFallback);
        DetachedFromVisualTree += (_, _) =>
        {
            _renderDeadline.Stop();
            ClearTemporaryDocument();
        };
    }

    public string? Html
    {
        get => GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    public void Print()
    {
        if (string.IsNullOrEmpty(Html))
        {
            return;
        }

        var loc = LocalizationService.Instance;
        try
        {
            if (_web.IsVisible && _adapterReady)
            {
                _web.ShowPrintUI();
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // Fall through to the explanatory dialog.
        }

        _ = DesktopDialogs.ShowMessageAsync(loc["WebViewUnavailable"], loc["PrintMessage"]);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HtmlProperty || change.Property == ZoomProperty)
        {
            if (string.IsNullOrEmpty(Html))
            {
                _renderDeadline.Stop();
                _web.IsVisible = false;
                _fallbackScroll.IsVisible = false;
            }
            else
            {
                _web.IsVisible = true;
                _fallbackScroll.IsVisible = false;
                _renderDeadline.Stop();
                _renderDeadline.Start();
                if (_adapterReady)
                    Render();
            }
        }
    }

    private void Render()
    {
        if (string.IsNullOrEmpty(Html))
            return;

        const string doctype = "<!doctype html>";
        var html = Html ?? string.Empty;
        if (html.StartsWith(doctype, StringComparison.OrdinalIgnoreCase))
            html = html[doctype.Length..];

        var policy = $"""<meta http-equiv="Content-Security-Policy" content="{MessageHtmlRenderer.ContentPolicy}"><meta name="referrer" content="no-referrer">""";
        var zoom = Math.Clamp(Zoom, 50, 200);
        var document = doctype + policy + $"<style>html {{ zoom: {zoom}% !important; }}</style>" + html;
        ClearTemporaryDocument();

        try
        {
            // WebView2 limits NavigateToString to 2 MB. Inline images can exceed that limit.
            if (OperatingSystem.IsWindows() && System.Text.Encoding.UTF8.GetByteCount(document) >= 1_900_000)
            {
                _temporaryDirectory = Directory.CreateTempSubdirectory("mail-message-");
                var path = Path.Combine(_temporaryDirectory.FullName, "message.html");
                File.WriteAllText(path, document);
                _localDocument = new Uri(path);
                _web.Navigate(_localDocument);
            }
            else
            {
                _embeddedDocument = OperatingSystem.IsWindows()
                    ? "data:text/html;charset=utf-8;base64," +
                      Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(document))
                    : null;
                _web.NavigateToString(document);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            ClearTemporaryDocument();
            ShowFallback();
        }
    }

    private void OfferLink(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https" or "mailto"))
            return;

        Dispatcher.UIThread.Post(async () =>
        {
            if (_openingLink || TopLevel.GetTopLevel(this) is not { } topLevel)
                return;

            _openingLink = true;
            try
            {
                var loc = LocalizationService.Instance;
                if (await DesktopDialogs.ConfirmAsync($"{loc["OpenMessageLinkConfirm"]}\n\n{uri.AbsoluteUri}", loc["OpenMessageLink"]))
                    await topLevel.Launcher.LaunchUriAsync(uri);
            }
            finally
            {
                _openingLink = false;
            }
        });
    }

    private void ShowFallback()
    {
        _renderDeadline.Stop();
        if (string.IsNullOrEmpty(Html))
            return;

        var reason = LocalizationService.Instance["WebViewUnavailable"];
        _fallback.FontSize = 14 * Math.Clamp(Zoom, 50, 200) / 100d;
        _fallback.Text = $"{reason}\n\n{MessageText.FromHtml(Html, '\n')}";
        _fallbackScroll.IsVisible = true;
        _web.IsVisible = false;
    }

    private void ClearTemporaryDocument()
    {
        if (_temporaryDirectory is { } directory)
        {
            try
            {
                File.Delete(Path.Combine(directory.FullName, "message.html"));
                directory.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A navigation or the platform browser may still own the file.
            }
        }
        _temporaryDirectory = null;
        _localDocument = null;
        _embeddedDocument = null;
    }
}
