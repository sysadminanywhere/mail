using System.Text;
using Microsoft.Extensions.Logging;

namespace Mail.App.Services;

/// <summary>
/// Writes warnings and errors to a size-limited log file and rotates old files.
/// Logging failures are ignored so diagnostics can never crash the application.
/// </summary>
public sealed class RotatingFileLoggerProvider : ILoggerProvider
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _fileName;
    private readonly long _maxBytes;
    private readonly int _maxFiles;
    private readonly LogLevel _minimumLevel;

    public RotatingFileLoggerProvider(
        string directory,
        string fileName = "mail.log",
        long maxBytes = 2 * 1024 * 1024,
        int maxFiles = 3,
        LogLevel minimumLevel = LogLevel.Warning)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("A log directory is required.", nameof(directory));
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("A log file name is required.", nameof(fileName));
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (maxFiles < 1)
            throw new ArgumentOutOfRangeException(nameof(maxFiles));

        _directory = directory;
        _fileName = fileName;
        _maxBytes = maxBytes;
        _maxFiles = maxFiles;
        _minimumLevel = minimumLevel;
    }

    public string CurrentLogPath => Path.Combine(_directory, _fileName);

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
    }

    private bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _minimumLevel;

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{level}] {category}: {message}";
        if (exception is not null)
            entry += Environment.NewLine + exception;
        entry += Environment.NewLine;
        var bytes = Encoding.UTF8.GetBytes(entry);

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var path = CurrentLogPath;
                var currentLength = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (currentLength > 0 && currentLength + bytes.Length > _maxBytes)
                {
                    if (_maxFiles == 1)
                    {
                        File.Delete(path);
                    }
                    else
                    {
                        Rotate(path);
                    }
                }

                using var stream = new FileStream(
                    path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Diagnostics must never take the application down.
            }
        }
    }

    private void Rotate(string path)
    {
        string BackupPath(int index) => Path.Combine(
            _directory, $"{Path.GetFileNameWithoutExtension(_fileName)}.{index}{Path.GetExtension(_fileName)}");

        var oldest = BackupPath(_maxFiles - 1);
        if (File.Exists(oldest))
            File.Delete(oldest);
        for (var index = _maxFiles - 2; index >= 1; index--)
        {
            var source = BackupPath(index);
            if (!File.Exists(source))
                continue;
            var destination = BackupPath(index + 1);
            if (File.Exists(destination))
                File.Delete(destination);
            File.Move(source, destination);
        }

        var firstBackup = BackupPath(1);
        if (File.Exists(firstBackup))
            File.Delete(firstBackup);
        File.Move(path, firstBackup);
    }

    private sealed class FileLogger(RotatingFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            provider.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
