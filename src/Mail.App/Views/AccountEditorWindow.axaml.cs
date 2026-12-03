using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class AccountEditorWindow : Window
{
    public AccountEditorWindow() => InitializeComponent();

    public AccountEditorWindow(AccountEditorViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.RequestClose += OnRequestClose;
        Closing += (_, args) => args.Cancel = !viewModel.CanClose;
        Closed += (_, _) =>
        {
            viewModel.CancelPendingSignIn();
            viewModel.RequestClose -= OnRequestClose;
        };
    }

    private async void OnEditSignatureClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountEditorViewModel account)
            return;

        if (await new SignatureEditorWindow(account).ShowDialog<SignatureEditorWindow.Result?>(this) is { } result)
        {
            account.Signature = result.Text;
            account.SignatureRtf = result.Rtf;
        }
    }

    private void OnRequestClose(object? sender, bool result)
    {
        try
        {
            Close(result);
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }
}
