using Avalonia.Media;

namespace Mail.App.Controls;

public static class MailIcons
{
    public static Geometry Mail { get; } = Geometry.Parse("M 3,5 H 21 V 19 H 3 Z M 3,6 L 12,13 L 21,6");
    public static Geometry MailOpen { get; } = Geometry.Parse("M 3,10 L 12,4 L 21,10 V 20 H 3 Z M 3,10 L 12,16 L 21,10");
    public static Geometry Inbox { get; } = Geometry.Parse("M 3,13 L 6,5 H 18 L 21,13 V 20 H 3 Z M 3,13 H 8 L 10,16 H 14 L 16,13 H 21");
    public static Geometry Folder { get; } = Geometry.Parse("M 3,7 V 19 H 21 V 8 H 11 L 9,5 H 3 Z");
    public static Geometry FolderPlus { get; } = Geometry.Parse("M 3,7 V 19 H 21 V 8 H 11 L 9,5 H 3 Z M 12,10 V 17 M 8.5,13.5 H 15.5");
    public static Geometry FolderMove { get; } = Geometry.Parse("M 3,7 V 19 H 21 V 8 H 11 L 9,5 H 3 Z M 7,13 H 17 M 14,10 L 17,13 L 14,16");
    public static Geometry Edit { get; } = Geometry.Parse("M 4,16 L 16,4 L 20,8 L 8,20 H 4 Z M 14,6 L 18,10");
    public static Geometry Paperclip { get; } = Geometry.Parse("M 8,13 L 14,7 A 2.5,2.5 0 0 1 17.5,10.5 L 10,18 A 4,4 0 0 1 4.3,12.3 L 13,3.6 A 5,5 0 0 1 20,10.7 L 11,19.7");
    public static Geometry Draft { get; } = Geometry.Parse("M 5,3 H 14 L 19,8 V 20 H 5 Z M 14,3 V 8 H 19 M 8,12 H 16 M 8,16 H 14");
    public static Geometry Send { get; } = Geometry.Parse("M 3,10 L 21,3 L 15,21 L 11,13 Z M 11,13 L 21,3");
    public static Geometry Trash { get; } = Geometry.Parse("M 3,6 H 21 M 9,6 V 3 H 15 V 6 M 5,6 L 6,21 H 18 L 19,6 M 10,10 V 17 M 14,10 V 17");
    public static Geometry Archive { get; } = Geometry.Parse("M 3,4 H 21 V 9 H 3 Z M 5,9 V 20 H 19 V 9 M 10,13 H 14");
    public static Geometry Spam { get; } = Geometry.Parse("M 8,3 H 16 L 21,8 V 16 L 16,21 H 8 L 3,16 V 8 Z M 12,7 V 13 M 12,16 V 16.4");
    public static Geometry NotSpam { get; } = Geometry.Parse("M 8,3 H 16 L 21,8 V 16 L 16,21 H 8 L 3,16 V 8 Z M 8,12 L 11,15 L 16,9");
    public static Geometry Refresh { get; } = Geometry.Parse("M 20,5 V 11 H 14 M 19.5,10 A 8,8 0 1 0 19,16");
    public static Geometry Settings { get; } = Geometry.Parse("M 9,3 H 15 L 16,6 L 19,6.5 L 21,10 L 19,12 L 21,14 L 19,17.5 L 16,18 L 15,21 H 9 L 8,18 L 5,17.5 L 3,14 L 5,12 L 3,10 L 5,6.5 L 8,6 Z M 15.2,12 A 3.2,3.2 0 1 1 8.8,12 A 3.2,3.2 0 1 1 15.2,12");
    public static Geometry Search { get; } = Geometry.Parse("M 16,10 A 6,6 0 1 1 4,10 A 6,6 0 1 1 16,10 M 14.5,14.5 L 21,21");
    public static Geometry Close { get; } = Geometry.Parse("M 5,5 L 19,19 M 19,5 L 5,19");
    public static Geometry ReplyAll { get; } = Geometry.Parse("M 7,5 L 2,10 L 7,15 M 12,5 L 7,10 L 12,15 M 7,10 H 13 C 18,10 21,13 21,18");
    public static Geometry Download { get; } = Geometry.Parse("M 12,3 V 15 M 7,10 L 12,15 L 17,10 M 4,16 V 21 H 20 V 16");
    public static Geometry External { get; } = Geometry.Parse("M 14,3 H 21 V 10 M 21,3 L 11,13 M 11,5 H 4 V 20 H 19 V 13");
    public static Geometry ChevronDown { get; } = Geometry.Parse("M 5,9 L 12,16 L 19,9");
    public static Geometry ChevronLeft { get; } = Geometry.Parse("M 15,5 L 8,12 L 15,19");
    public static Geometry ChevronRight { get; } = Geometry.Parse("M 9,5 L 16,12 L 9,19");
    public static Geometry Bullets { get; } = Geometry.Parse("M 8,6 H 21 M 8,12 H 21 M 8,18 H 21 M 3,6 H 3.1 M 3,12 H 3.1 M 3,18 H 3.1");
    public static Geometry NumberedList { get; } = Geometry.Parse("M 3,4 L 5,3 V 9 M 3,9 H 7 M 3,14 Q 7,12 7,15 L 3,20 H 7 M 11,6 H 21 M 11,12 H 21 M 11,18 H 21");
    public static Geometry Link { get; } = Geometry.Parse("M 10,8 L 13,5 A 4,4 0 0 1 19,11 L 16,14 M 8,10 L 5,13 A 4,4 0 0 0 11,19 L 14,16 M 8,16 L 16,8");
    public static Geometry AlignLeft { get; } = Geometry.Parse("M 3,5 H 21 M 3,10 H 15 M 3,15 H 21 M 3,20 H 15");
    public static Geometry AlignCenter { get; } = Geometry.Parse("M 3,5 H 21 M 6,10 H 18 M 3,15 H 21 M 6,20 H 18");
    public static Geometry AlignRight { get; } = Geometry.Parse("M 3,5 H 21 M 9,10 H 21 M 3,15 H 21 M 9,20 H 21");
    public static Geometry Source { get; } = Geometry.Parse("M 5,3 H 19 V 21 H 5 Z M 8,8 L 10,10 L 8,12 M 12,12 H 16 M 8,16 H 16");
    public static Geometry Print { get; } = Geometry.Parse("M 6,9 V 3 H 18 V 9 M 6,18 H 4 V 9 H 20 V 18 H 18 M 7,14 H 17 V 21 H 7 Z");
    public static Geometry Warning { get; } = Geometry.Parse("M 12,3 L 22,20 H 2 Z M 12,9 V 14 M 12,17 V 17.5");
    public static Geometry Clock { get; } = Geometry.Parse("M 12,3 A 9,9 0 1 0 12,21 A 9,9 0 1 0 12,3 M 12,7 V 12 L 15.5,14");
}
