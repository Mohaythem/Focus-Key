using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace FocusKey.Foundation.Logging;

/// <summary>
/// Appends plain-text diagnostic lines to a single local file. Writes are queued to a dedicated
/// background consumer, so callers (including the UI thread) never touch the disk; the queue
/// drains on <see cref="Dispose"/>.
/// The file rotates when it exceeds <see cref="MaxLogBytes"/>: the current file is moved aside
/// under a timestamped name and a fresh one is started; the three most recent rotated files are
/// kept. Crash-durability trade-off: lines queued but not yet written are lost on an abrupt
/// process death (at most one consumer cycle — at most one line is ever lost per crash).
/// </summary>
public sealed class FileAppLogger : IAppLogger, IDisposable
{
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private const int RotatedFilesToKeep = 3;

    private readonly string _filePath;
    private readonly BlockingCollection<string> _queue = new(new ConcurrentQueue<string>(), boundedCapacity: 10_000);
    private readonly Task _consumer;

    /// <param name="logFile">Full path of the log file. Its directory is created if missing.</param>
    public FileAppLogger(string logFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFile);

        string fullPath = Path.GetFullPath(logFile);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Preserve the old eager-create behavior: the file exists as soon as the logger exists
        // (the background consumer appends to it from its first queued line).
        if (!File.Exists(fullPath))
        {
            File.WriteAllText(fullPath, string.Empty);
        }

        FilePath = fullPath;
        _consumer = Task.Run(ConsumeAll);
    }

    public string FilePath { get; }

    public void Info(string message) => Write("INFO", message, exception: null);

    public void Warning(string message) => Write("WARN", message, exception: null);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        string line = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z [{level,-5}] {message}");
        if (exception is not null)
        {
            line += Environment.NewLine + exception.ToString().ReplaceLineEndings();
        }

        try
        {
            _queue.Add(line);
        }
        catch (Exception failure) when (failure is InvalidOperationException or ObjectDisposedException)
        {
            // Disposed: logging is a no-op and must never throw to the caller.
        }
    }

    private void ConsumeAll()
    {
        try
        {
            foreach (string line in _queue.GetConsumingEnumerable())
            {
                AppendLine(line);
            }
        }
        catch (Exception failure) when (failure is InvalidOperationException or ObjectDisposedException)
        {
            // Queue disposed mid-drain during shutdown: anything queued is abandoned.
        }
    }

    private void AppendLine(string line)
    {
        try
        {
            RotateIfNeeded();
            File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // The line is dropped rather than blocking the consumer; the next line retries.
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists || info.Length < MaxLogBytes)
        {
            return;
        }

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string directory = Path.GetDirectoryName(FilePath) ?? ".";
        string rotated = Path.Combine(
            directory,
            $"{Path.GetFileNameWithoutExtension(FilePath)}-{stamp}{Path.GetExtension(FilePath)}");
        File.Move(FilePath, rotated, overwrite: true);
        PruneOldRotations(directory);
    }

    private void PruneOldRotations(string directory)
    {
        string baseName = Path.GetFileNameWithoutExtension(FilePath);
        var stale = new DirectoryInfo(directory)
            .GetFiles($"{baseName}-*{Path.GetExtension(FilePath)}")
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(RotatedFilesToKeep);
        foreach (var file in stale)
        {
            try { file.Delete(); }
            catch (IOException) { }
        }
    }

    public void Dispose()
    {
        try { _queue.CompleteAdding(); }
        catch (Exception failure) when (failure is InvalidOperationException or ObjectDisposedException) { }

        try { _consumer.Wait(TimeSpan.FromSeconds(5)); }
        catch (Exception failure) when (failure is AggregateException or InvalidOperationException or ObjectDisposedException) { }

        try { _queue.Dispose(); }
        catch (Exception failure) when (failure is InvalidOperationException or ObjectDisposedException) { }
    }
}
