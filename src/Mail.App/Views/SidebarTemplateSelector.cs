using System.Windows;
using System.Windows.Controls;

namespace Mail.App.Views;

public sealed class SidebarTemplateSelector : DataTemplateSelector
{
    public DataTemplate? AccountTemplate { get; set; }

    public DataTemplate? ItemTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is ViewModels.SidebarItem { Kind: ViewModels.SidebarItemKind.Account } && AccountTemplate is not null)
        {
            return AccountTemplate;
        }

        return ItemTemplate ?? base.SelectTemplate(item, container);
    }
}
