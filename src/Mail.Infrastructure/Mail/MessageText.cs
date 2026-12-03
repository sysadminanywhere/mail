using System.Text;
using MimeKit.Text;

namespace Mail.Infrastructure.Mail;

public static class MessageText
{
    public static string FromHtml(string html, char blockSeparator = ' ')
    {
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader) { DecodeCharacterReferences = true };
        var visible = new StringBuilder();
        HtmlTagId? hidden = null;
        while (tokenizer.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag)
            {
                if (hidden is not null)
                {
                    if (tag.IsEndTag && tag.Id == hidden)
                    {
                        hidden = null;
                    }
                }
                else if (!tag.IsEndTag && tag.Id is HtmlTagId.Script or HtmlTagId.Style or HtmlTagId.Head)
                {
                    hidden = tag.Id;
                }
                else if (tag.Name.ToLowerInvariant() is "br" or "p" or "div" or "li" or "td" or "tr")
                {
                    visible.Append(blockSeparator);
                }
            }
            else if (hidden is null && token is HtmlDataToken data)
            {
                visible.Append(data.Data);
            }
        }

        return visible.ToString();
    }
}
