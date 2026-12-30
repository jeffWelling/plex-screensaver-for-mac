using Montage.Windows.Interop;

namespace Montage.Windows.Imaging;

/// <summary>
/// The installed WIC decoders, asked of WIC itself: the registry's decoder category does not list
/// codecs that arrive as Store packages (HEIF, AVIF, WebP).
/// </summary>
internal static unsafe class WicDecoders
{
    private static readonly string[] Fallback =
        [".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".dib", ".gif", ".tif", ".tiff", ".ico"];

    public static IReadOnlySet<string> SupportedExtensions()
    {
        try { return Extensions(Enumerate()); }
        catch (Exception error) when (error is not OutOfMemoryException) { return Extensions([]); }
    }

    /// <summary>Extensions of the codecs that claim an image MIME type, or the built-in list.</summary>
    internal static IReadOnlySet<string> Extensions(IEnumerable<(string MimeTypes, string FileExtensions)> codecs)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mimeTypes, extensions) in codecs)
        {
            if (!mimeTypes.Split(',').Any(m => m.Trim().StartsWith("image/", StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var extension in extensions.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (extension.Length > 1 && extension[0] == '.') result.Add(extension);
        }
        if (result.Count == 0) result.UnionWith(Fallback);
        return result;
    }

    private static List<(string, string)> Enumerate()
    {
        var result = new List<(string, string)>();
        var factoryClass = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
        var factoryInterface = new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
        var codecInfo = new Guid("e87a44c4-b76e-4c47-8b09-298eb12a2714");
        if (NativeMethods.CoCreateInstance(factoryClass, 0, 1 /* in-process */, factoryInterface, out var factory) < 0) return result;
        nint enumerator = 0;
        try
        {
            // IWICImagingFactory::CreateComponentEnumerator(WICDecoder, default, &enumerator)
            var create = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Method(factory, 23);
            if (create(factory, 1, 0, &enumerator) < 0) return result;
            var next = (delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)Method(enumerator, 3);
            while (true)
            {
                nint component = 0, info = 0;
                uint fetched = 0;
                if (next(enumerator, 1, &component, &fetched) != 0 || fetched != 1) return result;
                try
                {
                    var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(component, 0);
                    if (query(component, &codecInfo, &info) < 0) continue;
                    // IWICBitmapCodecInfo::GetMimeTypes and GetFileExtensions
                    result.Add((Text(info, 16), Text(info, 17)));
                }
                finally
                {
                    Release(info);
                    Release(component);
                }
            }
        }
        finally
        {
            Release(enumerator);
            Release(factory);
        }
    }

    private static void* Method(nint instance, int slot) => (*(void***)instance)[slot];

    private static void Release(nint instance)
    {
        if (instance != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Method(instance, 2))(instance);
    }

    private static string Text(nint info, int slot)
    {
        var get = (delegate* unmanaged[Stdcall]<nint, uint, char*, uint*, int>)Method(info, slot);
        uint length = 0;
        if (get(info, 0, null, &length) < 0 || length is 0 or > 4096) return "";
        var buffer = new char[length];
        fixed (char* pointer = buffer)
            return get(info, length, pointer, &length) < 0 ? "" : new string(pointer);
    }
}
