namespace Mail.App.Services;

public static class CacheStorage
{
    private static readonly string[] CacheFolders = ["Attachments", "WebView2"];

    public static long GetFileCacheSize(string dataDirectory) =>
        GetRoots(dataDirectory).Sum(GetDirectorySize);

    public static long ClearFileCache(string dataDirectory)
    {
        var roots = GetRoots(dataDirectory).ToArray();
        var before = roots.Sum(GetDirectorySize);
        foreach (var root in roots)
            DeleteDirectoryContents(root);
        var after = roots.Sum(GetDirectorySize);
        return Math.Max(0, before - after);
    }

    public static long GetDirectorySize(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return 0;

        long total = 0;
        var pending = new Stack<string>();
        try
        {
            var info = new DirectoryInfo(directory);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return 0;
            pending.Push(info.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(current).EnumerateFileSystemInfos();
                foreach (var entry in entries)
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    if (entry is FileInfo file)
                        total += file.Length;
                    else if (entry is DirectoryInfo child)
                        pending.Push(child.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Inaccessible cache entries are skipped while measuring.
            }
        }

        return total;
    }

    private static IEnumerable<string> GetRoots(string dataDirectory) =>
        CacheFolders.Select(folder => Path.Combine(dataDirectory, folder));

    private static void DeleteDirectoryContents(string directory)
    {
        string[] entries;
        try
        {
            if (!Directory.Exists(directory))
                return;
            entries = Directory.GetFileSystemEntries(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            try
            {
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (attributes.HasFlag(FileAttributes.Directory))
                    Directory.Delete(entry, recursive: true);
                else
                {
                    File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Files in use (for example WebView data) are removed on the next attempt.
            }
        }
    }
}
