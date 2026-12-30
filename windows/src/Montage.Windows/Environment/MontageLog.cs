using System.Globalization;
using System.IO;
using System.Text;

namespace Montage.Windows.Platform;

/// <summary>
/// logs\montage.log, rolled at 1 MB with one backup. It takes event names and numbers only, so
/// titles, addresses and credentials cannot reach it. Never throws.
/// </summary>
public sealed class MontageLog(string dataDirectory, long maximumBytes = 1024 * 1024)
{
    private readonly Lock _lock = new();
    private readonly string _path = Path.Combine(dataDirectory, "logs", "montage.log");

    public void Write(string eventName, params long[] values)
    {
        var line = new StringBuilder();
        line.Append(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z' ", CultureInfo.InvariantCulture));
        line.Append(CultureInfo.InvariantCulture, $"{Environment.ProcessId} ");
        // Anything that is not part of an event name is dropped.
        foreach (var c in eventName.Take(80))
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') line.Append(c);
        foreach (var value in values) line.Append(CultureInfo.InvariantCulture, $" {value}");
        line.Append('\n');
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var stream = Open();
                try
                {
                    if (stream.Length >= maximumBytes)
                    {
                        File.Move(_path, _path + ".1", overwrite: true);
                        stream.Dispose();
                        stream = Open();
                    }
                    stream.Write(Encoding.ASCII.GetBytes(line.ToString()));
                }
                finally { stream.Dispose(); }
            }
            catch (Exception) { } // logging must not take the screensaver down
        }
    }

    // One writer at a time, across processes: Windows appends at the end each handle saw when it
    // opened, so two writers would overwrite each other, and two could roll the same file.
    private FileStream Open()
    {
        var deadline = Environment.TickCount64 + 250;
        while (true)
        {
            try { return new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete); }
            catch (IOException) when (Environment.TickCount64 < deadline) { Thread.Sleep(2); }
        }
    }

    public void Failure(string eventName, Exception error) =>
        Write($"{eventName}.{error.GetType().Name}", error.HResult);
}
