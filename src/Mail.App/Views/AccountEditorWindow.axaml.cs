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
        Closed += (_, _) => viewModel.RequestClose -= OnRequestClose;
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
