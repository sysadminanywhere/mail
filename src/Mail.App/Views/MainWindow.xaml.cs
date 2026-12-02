using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Mail.App.Localization;
using Mail.App.ViewModels;
using Forms = System.Windows.Forms;

namespace Mail.App.Views;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private static readonly Uri MailIconUri = new("pack://application:,,,/Mail.App;component/Assets/Mail.ico");
    private readonly MainViewModel _viewModel;
    private Forms.NotifyIcon? _notificationIcon;
    private System.Drawing.Icon? _trayIconImage;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        Icon = BitmapFrame.Create(MailIconUri);
        TaskbarItemInfo = new TaskbarItemInfo();
        _viewModel.PropertyChanged += OnViewModelChanged;
        _viewModel.NewMailReceived += OnNewMailReceived;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        CreateNotificationIcon();
        UpdateUnreadBadge();
        await _viewModel.InitializeAsync();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.UnreadInboxCount))
        {
            UpdateUnreadBadge();
        }
    }

    private void UpdateUnreadBadge()
    {
        var count = _viewModel.UnreadInboxCount;
        var description = count > 0
            ? LocalizationService.Instance.Format("UnreadInboxCount", count)
            : LocalizationService.Instance["AppTitle"];
        TaskbarItemInfo.Overlay = CreateUnreadBadge(count);
        TaskbarItemInfo.Description = description;
        if (_notificationIcon is not null)
        {
            _notificationIcon.Text = description;
        }
    }

    private static ImageSource? CreateUnreadBadge(int count)
    {
        if (count <= 0)
        {
            return null;
        }

        var label = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 25 - 4 * label.Length, Brushes.White, 1);
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0, 98, 175)), null, new Point(16, 16), 16, 16);
            context.DrawText(text, new Point((32 - text.Width) / 2, (32 - text.Height) / 2));
        }

        var badge = new DrawingImage(drawing);
        badge.Freeze();
        return badge;
    }

    private void CreateNotificationIcon()
    {
        using var stream = Application.GetResourceStream(MailIconUri).Stream;
        using var icon = new System.Drawing.Icon(stream, 16, 16);
        _trayIconImage = (System.Drawing.Icon)icon.Clone();
        _notificationIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconImage,
            Text = LocalizationService.Instance["AppTitle"],
            Visible = true,
        };
        _notificationIcon.BalloonTipClicked += (_, _) => ActivateMailWindow();
        _notificationIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                ActivateMailWindow();
            }
        };
    }

    private void OnNewMailReceived(object? sender, int count)
    {
        var loc = LocalizationService.Instance;
        _notificationIcon?.ShowBalloonTip(5000, loc["AppTitle"], loc.Format("NewMailNotification", count),
            Forms.ToolTipIcon.Info);
    }

    private void ActivateMailWindow()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel.NewMailReceived -= OnNewMailReceived;
        _notificationIcon?.Dispose();
        _trayIconImage?.Dispose();
        _viewModel.Dispose();
    }
}
