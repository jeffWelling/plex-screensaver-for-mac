namespace Montage.Core.Imaging;

/// <summary>
/// File access for the caches and settings several Montage processes share. Windows refuses to
/// replace or delete a file that another handle holds, so operations tolerate a short refusal.
/// </summary>
internal static class CacheFiles
{
    private static readonly TimeSpan Refusal = TimeSpan.FromMilliseconds(500);

    public static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;

    /// <summary>
    /// Exclusive across processes until disposed. Waits only while another holder has the file;
    /// a missing directory or refused access throws at once.
    /// </summary>
    public static FileStream Lock(string path) =>
        Retry(() => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
            IsSharingViolation, TimeSpan.FromSeconds(10));

    /// <summary>Null if the file does not exist. Throws if it exists and cannot be read.</summary>
    public static byte[]? Read(string path, TimeSpan? timeout = null) => Retry(() =>
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return data;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }, IsRefusal, timeout ?? Refusal);

    public static bool TryWrite(string path, byte[] data)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            Replace(temporary, path);
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            TryDelete(temporary);
            return false;
        }
    }

    /// <summary>Atomically moves a finished file over another. Throws if it stays refused.</summary>
    public static void Replace(string source, string destination, TimeSpan? timeout = null) =>
        Retry(() => { File.Move(source, destination, overwrite: true); return true; }, IsRefusal, timeout ?? Refusal);

    /// <summary>A file that cannot be deleted now is picked up by a later cleanup.</summary>
    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (IsFileError(error)) { }
    }

    // Sharing and lock violations are plain IOExceptions; a missing path is a subclass.
    private static bool IsSharingViolation(Exception error) => error.GetType() == typeof(IOException);

    // Windows reports replacing a file that is open as access denied.
    private static bool IsRefusal(Exception error) => IsSharingViolation(error) || error is UnauthorizedAccessException;

    private static T Retry<T>(Func<T> action, Func<Exception, bool> passing, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            try { return action(); }
            catch (Exception error) when (passing(error) && Environment.TickCount64 < deadline) { Thread.Sleep(10); }
        }
    }
}
