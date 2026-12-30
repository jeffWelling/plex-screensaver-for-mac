using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Montage.Core.Providers;
using Montage.Windows.Interop;

namespace Montage.Windows.IO;

/// <summary>
/// Reads a file only if the handle that was opened resolves to exactly the requested place below
/// the root, so a link or junction swapped in after a folder scan is never followed.
/// </summary>
public sealed unsafe class WindowsContainedFileReader : IContainedFileReader
{
    public byte[] Read(string root, string relativePath, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var parts = relativePath.Split('/', '\\');
        // ':' would name a drive or an alternate data stream.
        if (parts.Any(p => p is "" or "." or ".." || p.Contains(':'))) throw Missing();
        var relative = string.Join('\\', parts);
        var rootPath = Extended(Path.GetFullPath(root));

        using var directory = NativeMethods.CreateFile(rootPath, NativeMethods.FileReadAttributes, NativeMethods.ShareAll,
            0, NativeMethods.OpenExisting, NativeMethods.FlagBackupSemantics, 0);
        if (directory.IsInvalid || !IsDirectory(directory))
            throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain);

        using var file = NativeMethods.CreateFile(rootPath.TrimEnd('\\') + "\\" + relative,
            NativeMethods.GenericRead, NativeMethods.ShareAll, 0, NativeMethods.OpenExisting,
            NativeMethods.FlagSequentialScan, 0);
        // Without backup semantics a directory fails to open.
        if (file.IsInvalid) throw Missing(new Win32Exception(Marshal.GetLastPInvokeError()));
        if (NativeMethods.GetFileType(file) != NativeMethods.FileTypeDisk || IsDirectory(file)
            || !IsInPlace(directory, relative, file)) throw Missing();

        ct.ThrowIfCancellationRequested();
        try
        {
            using var stream = new FileStream(file, FileAccess.Read);
            if (stream.Length == 0 || stream.Length > maximumBytes) throw Missing();
            using var body = new MemoryStream((int)stream.Length);
            var buffer = new byte[64 * 1024];
            // One byte past the limit shows the caller that the file grew.
            while (body.Length <= maximumBytes)
            {
                ct.ThrowIfCancellationRequested();
                var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, maximumBytes + 1 - body.Length));
                if (count == 0) break;
                body.Write(buffer, 0, count);
            }
            return body.ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Missing(error);
        }
    }

    /// <summary>
    /// Whether a final path is the root's final path plus the relative name, without regard to
    /// case. That implies containment on a separator boundary and that nothing redirected.
    /// </summary>
    internal static bool IsInPlace(string finalRoot, string relative, string finalPath) =>
        string.Equals(finalRoot.TrimEnd('\\') + "\\" + relative, finalPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The \\?\ form lifts the 260-character limit of CreateFileW.</summary>
    internal static string Extended(string fullPath) =>
        fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) ? fullPath
        : fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..]
        : @"\\?\" + fullPath;

    private static bool IsInPlace(SafeFileHandle directory, string relative, SafeFileHandle file)
    {
        // Some network file systems cannot normalize names; then compare both names as opened.
        foreach (var flags in new[] { NativeMethods.FileNameNormalized, NativeMethods.FileNameOpened })
        {
            if (FinalPath(directory, flags) is { } rootName && FinalPath(file, flags) is { } fileName)
                return IsInPlace(rootName, relative, fileName);
        }
        return false;
    }

    private static string? FinalPath(SafeFileHandle handle, uint flags)
    {
        var buffer = new char[512];
        while (true)
        {
            uint length;
            fixed (char* pointer = buffer)
                length = NativeMethods.GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, flags);
            if (length == 0) return null;
            if (length < buffer.Length) return new string(buffer, 0, (int)length);
            buffer = new char[length + 1];
        }
    }

    private static bool IsDirectory(SafeFileHandle handle)
    {
        var information = stackalloc uint[13];
        return NativeMethods.GetFileInformationByHandle(handle, information)
            && (information[0] & NativeMethods.FileAttributeDirectory) != 0;
    }

    private static LocalArtworkException Missing(Exception? inner = null) =>
        new(LocalArtworkError.MissingArtwork, inner);
}
