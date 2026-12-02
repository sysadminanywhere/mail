using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.Core;
using Microsoft.Web.WebView2.Core;

namespace Mail.App.Controls;

public partial class HtmlMessageView : UserControl
{
    public static readonly DependencyProperty HtmlProperty = DependencyProperty.Register(
        nameof(Html),
        typeof(string),
        typeof(HtmlMessageView),
        new PropertyMetadata(string.Empty, OnHtmlChanged));

    private const string DocumentOrigin = "https://mail-document.invalid/";
    private string? _documentUri;
    private ulong _navigationId;
    private bool _ready;
    private bool _failed;

    public HtmlMessageView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public string Html
    {
        get => (string)GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    private static void OnHtmlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((HtmlMessageView)d).Navigate();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_ready || _failed)
        {
            return;
        }

        try
        {
            AppPaths.EnsureCreated();
            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: AppPaths.WebViewDataDirectory);

            await Web.EnsureCoreWebView2Async(environment);

            Web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Web.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            Web.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
            Web.CoreWebView2.Settings.AreHostObjectsAllowed = false;
            Web.CoreWebView2.Settings.IsScriptEnabled = false;
            Web.CoreWebView2.Settings.IsWebMessageEnabled = false;

            Web.CoreWebView2.NavigationStarting += OnNavigationStarting;
            Web.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
            Web.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            Web.CoreWebView2.AddWebResourceRequestedFilter("https://*/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.Document);
            Web.CoreWebView2.AddWebResourceRequestedFilter("http://*/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.Document);
            Web.CoreWebView2.WebResourceRequested += OnWebResourceRequested;

            _ready = true;
            Navigate();
        }
        catch
        {
            _failed = true;
            ShowFallback("WebViewUnavailable");
        }
    }

    private void Navigate()
    {
        if (!_ready)
        {
            return;
        }

        try
        {
            _documentUri = DocumentOrigin + Guid.NewGuid().ToString("N");
            Web.CoreWebView2.Navigate(_documentUri);
        }
        catch
        {
            ShowFallback("MessageDisplayError");
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var environment = Web.CoreWebView2.Environment;
        if (e.ResourceContext == CoreWebView2WebResourceContext.Document &&
            string.Equals(e.Request.Uri, _documentUri, StringComparison.Ordinal))
        {
            var content = new MemoryStream(Encoding.UTF8.GetBytes(Html ?? string.Empty), writable: false);
            e.Response = environment.CreateWebResourceResponse(content, 200, "OK",
                $"Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {MessageHtmlRenderer.ContentPolicy}\r\n" +
                "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff");
            return;
        }

        e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_documentUri is not null &&
            (string.Equals(e.Uri, _documentUri, StringComparison.Ordinal) ||
             e.Uri.StartsWith(_documentUri + "#", StringComparison.Ordinal)))
        {
            _navigationId = e.NavigationId;
            return;
        }

        e.Cancel = true;
        if (e.IsUserInitiated && !e.Uri.StartsWith(DocumentOrigin, StringComparison.Ordinal))
        {
            OpenInBrowser(e.Uri);
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.NavigationId != _navigationId)
        {
            return;
        }

        if (e.IsSuccess)
        {
            Fallback.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
        }
        else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            ShowFallback("MessageDisplayError");
        }
    }

    private void ShowFallback(string resourceKey)
    {
        Web.Visibility = Visibility.Collapsed;
        Fallback.Text = LocalizationService.Instance[resourceKey];
        Fallback.Visibility = Visibility.Visible;
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.IsUserInitiated && !e.Uri.StartsWith(DocumentOrigin, StringComparison.Ordinal))
        {
            OpenInBrowser(e.Uri);
        }
    }

    private static void OpenInBrowser(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)
            || !(uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                 || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                 || uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore a missing default browser.
        }
    }
}
