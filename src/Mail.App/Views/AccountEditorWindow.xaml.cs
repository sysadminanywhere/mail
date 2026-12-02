using System.Windows;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class AccountEditorWindow : Wpf.Ui.Controls.FluentWindow
{
    public AccountEditorWindow(AccountEditorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += OnRequestClose;
        Closed += (_, _) => viewModel.RequestClose -= OnRequestClose;
    }

    private void OnRequestClose(object? sender, bool result)
    {
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }
}
