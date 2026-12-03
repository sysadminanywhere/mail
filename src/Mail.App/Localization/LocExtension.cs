using Avalonia.Data;
using Avalonia.Markup.Xaml;

namespace Mail.App.Localization;

public sealed class LocExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => new Binding($"[{key}]")
    {
        Source = LocalizationService.Instance,
        Mode = BindingMode.OneWay,
    };
}
