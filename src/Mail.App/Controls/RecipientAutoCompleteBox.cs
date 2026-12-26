using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Mail.Core.Domain;

namespace Mail.App.Controls;

public sealed class RecipientAutoCompleteBox : AutoCompleteBox
{
    protected override Type StyleKeyOverride => typeof(AutoCompleteBox);

    public RecipientAutoCompleteBox()
    {
        FilterMode = AutoCompleteFilterMode.Custom;
        MinimumPrefixLength = 0;
        MinimumPopulateDelay = TimeSpan.FromMilliseconds(60);
        MaxDropDownHeight = 220;
        ClearSelectionOnLostFocus = false;
        ItemFilter = (search, item) => item is RecipientContact contact &&
            RecipientAddress.Matches(contact,
                RecipientAddress.QueryFromSegment(RecipientAddress.CurrentSegment(search ?? string.Empty)));
        ItemSelector = (search, item) => item is RecipientContact contact
            ? RecipientAddress.CompleteSegment(search, contact)
            : search ?? string.Empty;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (string.IsNullOrEmpty(Text))
            return;

        // AutoCompleteBox selects all text on focus; recipient lists should be edited at the caret instead.
        var textBox = this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        if (textBox is null)
            return;
        var end = textBox.Text?.Length ?? 0;
        textBox.SelectionStart = end;
        textBox.SelectionEnd = end;
        textBox.CaretIndex = end;
    }
}
