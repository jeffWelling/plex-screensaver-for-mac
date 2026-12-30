using System.Globalization;
using Montage.Core.Imaging;

namespace Montage.Core.Settings;

/// <summary>
/// Tells other Montage processes that settings changed. The file carries no settings or
/// credentials, only a sender ID and sequence. Senders take a lock and look at the file before
/// replacing it, so another process's notice is never overwritten unseen.
/// </summary>
public sealed class ConfigurationChangeSignal : IDisposable
{
    private const string FileName = "configuration.signal";
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly string _senderId = Guid.NewGuid().ToString("N");
    private readonly TimeSpan _debounce;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private long _sequence;
    private string _lastSeen;
    private bool _missed;
    private bool _disposed;

    public ConfigurationChangeSignal(string dataDirectory, TimeSpan? debounce = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, FileName);
        _debounce = debounce ?? TimeSpan.FromMilliseconds(100);
        _lastSeen = Read() ?? "";
        _timer = new Timer(_ => Deliver());
        _watcher = new FileSystemWatcher(dataDirectory, FileName)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileEvent;
        _watcher.Error += (_, _) => Schedule(); // overflowed: look at the file anyway
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Raised on a thread-pool thread for another sender's changes, never for this instance's.</summary>
    public event Action? Changed;

    /// <summary>Best effort: a failed signal leaves other processes to pick settings up later.</summary>
    public void Notify()
    {
        lock (_lock)
        {
            var temporary = $"{_path}.{_senderId}.tmp";
            try
            {
                using var fileLock = CacheFiles.Lock(_path + ".lock");
                // Another sender's notice that has not been delivered yet, or cannot be read.
                if (Read() is { } current ? current.Length > 0 && current != _lastSeen : File.Exists(_path))
                {
                    _missed = true;
                    if (!_disposed) _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
                }
                var content = string.Create(CultureInfo.InvariantCulture, $"{_senderId} {++_sequence}");
                File.WriteAllText(temporary, content);
                File.Move(temporary, _path, overwrite: true);
                _lastSeen = content;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => Schedule();

    private void Schedule()
    {
        lock (_lock)
            if (!_disposed) _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
    }

    private void Deliver()
    {
        lock (_lock)
        {
            if (_disposed) return;
            var foreign = _missed;
            _missed = false;
            // Own writes are already in _lastSeen.
            if (Read() is { Length: > 0 } content && content != _lastSeen)
            {
                _lastSeen = content;
                foreign = true;
            }
            if (!foreign) return;
        }
        Changed?.Invoke();
    }

    private string? Read()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _watcher.Dispose();
        _timer.Dispose();
    }
}
