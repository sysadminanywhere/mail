using System.IO;

namespace Mail.App.ViewModels;

public sealed class ComposeAttachmentItem
{
    public ComposeAttachmentItem(string filePath)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        try
        {
            Size = new FileInfo(filePath).Length;
        }
        catch (IOException)
        {
            Size = 0;
        }
    }

    public string FilePath { get; }

    public string FileName { get; }

    public long Size { get; }

    public string SizeText => FileSizeFormatter.Format(Size);
}
