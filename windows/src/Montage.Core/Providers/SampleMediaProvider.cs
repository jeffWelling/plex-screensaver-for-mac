using System.Globalization;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;

namespace Montage.Core.Providers;

/// <summary>Development artwork: needs no account and never contacts a media server.</summary>
public sealed class SampleMediaProvider : IMediaProvider
{
    private readonly IArtworkCodec _codec;
    private readonly bool _offline;
    private readonly TimeSpan _latency;

    public SampleMediaProvider(IArtworkCodec codec, bool offline = false, TimeSpan latency = default)
    {
        _codec = codec;
        _offline = offline;
        _latency = latency;
    }

    public string ServerName => "Sample artwork";

    public async Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct)
    {
        await WaitAsync(ct).ConfigureAwait(false);
        return [new MediaLibrary("samples", "Sample artwork", "movies")];
    }

    public async Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct)
    {
        await WaitAsync(ct).ConfigureAwait(false);
        return Enumerable.Range(1, 48).Select(index => new MediaItem
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"sample-{index}"),
            Title = string.Create(CultureInfo.InvariantCulture, $"Sample Movie {index}"),
            Year = 2000 + index % 25,
            ArtPaths = new Dictionary<ImageSourceType, string>
            {
                [ImageSourceType.Fanart] = string.Create(CultureInfo.InvariantCulture, $"/sample/{index}/background"),
                [ImageSourceType.Posters] = string.Create(CultureInfo.InvariantCulture, $"/sample/{index}/poster"),
            },
            LibraryId = "samples",
        }).ToList();
    }

    public async Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct)
    {
        await WaitAsync(ct).ConfigureAwait(false);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number : 1;
        var w = Math.Clamp(width, 8, 2048);
        var h = Math.Clamp(height, 8, 2048);
        return await Task.Run(() => _codec.CreateFromBgra(w, h, Draw(index, w, h)), ct).ConfigureAwait(false);
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_latency > TimeSpan.Zero) await Task.Delay(_latency, ct).ConfigureAwait(false);
        if (_offline) throw new MediaNetworkException(MediaNetworkError.Unavailable);
    }

    // A diagonal gradient, a translucent circle and a frame. Coordinates have y upwards, as on the
    // Mac; the buffer's first row is the top.
    private static byte[] Draw(int index, int w, int h)
    {
        double Channel(int factor) => Math.Clamp((long)index * factor % 255 / 255.0, 0, 1);
        double[] colors = [Channel(113), Channel(79), Channel(47)]; // blue, green, red
        var pixels = new byte[w * h * 4];
        var side = Math.Min(w, h);
        double centerX = w * 0.55, centerY = h * 0.5, radius = side * 0.65 / 2;
        double left = w * 0.08, right = w * 0.92, bottom = h * 0.1, top = h * 0.9, half = side / 160.0;
        var diagonal = (double)w * w + (double)h * h;
        var offset = 0;
        for (var row = 0; row < h; row++)
        {
            var y = h - row - 0.5;
            for (var column = 0; column < w; column++, offset += 4)
            {
                var x = column + 0.5;
                var t = (x * w + y * h) / diagonal;
                var circle = (x - centerX) * (x - centerX) + (y - centerY) * (y - centerY) <= radius * radius;
                var frame = x >= left - half && x <= right + half && y >= bottom - half && y <= top + half
                    && !(x > left + half && x < right - half && y > bottom + half && y < top - half);
                for (var channel = 0; channel < 3; channel++)
                {
                    var from = colors[channel] * 0.7 + 0.15;
                    var value = from + (colors[channel] * 0.2 - from) * t;
                    if (circle) value += (1 - value) * 0.15;
                    if (frame) value += (1 - value) * 0.3;
                    pixels[offset + channel] = (byte)Math.Round(value * 255);
                }
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }
}
