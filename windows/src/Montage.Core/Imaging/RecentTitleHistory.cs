using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Montage.Core.Imaging;

/// <summary>
/// Only hashed title identities are retained. History is optional for previews and test runs,
/// and each provider/server/account has an independent file.
/// </summary>
public sealed class RecentTitleHistory
{
    public const int MaxEntries = 200;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private static readonly Lock ProcessLock = new();
    private readonly string _directory;
    private readonly Func<DateTimeOffset> _now;

    public RecentTitleHistory(string cacheNamespace, string cacheDirectory, Func<DateTimeOffset>? now = null)
    {
        _directory = Path.Combine(cacheDirectory, "recent-titles-v1", Digest(cacheNamespace));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Keyed by <see cref="Digest"/> of the title key. Empty if the history cannot be read.</summary>
    public Task<IReadOnlyDictionary<string, DateTimeOffset>> DatesAsync() =>
        Task.Run<IReadOnlyDictionary<string, DateTimeOffset>>(() => Transaction(_ => { }));

    public Task RecordDisplayedAsync(string titleKey) =>
        Task.Run(() => { Transaction(entries => entries[Digest(titleKey)] = _now()); });

    private Dictionary<string, DateTimeOffset> Transaction(Action<Dictionary<string, DateTimeOffset>> body)
    {
        lock (ProcessLock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                using var fileLock = CacheFiles.Lock(Path.Combine(_directory, "history.lock"));
                var file = Path.Combine(_directory, "history.json");
                var data = CacheFiles.Read(file);
                var entries = Parse(data);
                var oldest = _now() - MaxAge;
                var newest = _now() + TimeSpan.FromSeconds(60);
                foreach (var (key, date) in entries.ToList())
                    if (date < oldest || date > newest) entries.Remove(key);
                body(entries);
                if (entries.Count > MaxEntries)
                    entries = entries.OrderByDescending(e => e.Value).Take(MaxEntries).ToDictionary(StringComparer.Ordinal);
                var updated = JsonSerializer.SerializeToUtf8Bytes(entries);
                if (data is null ? entries.Count > 0 : !updated.AsSpan().SequenceEqual(data))
                    CacheFiles.TryWrite(file, updated);
                return entries;
            }
            catch (Exception error) when (CacheFiles.IsFileError(error)) { return []; }
        }
    }

    private static Dictionary<string, DateTimeOffset> Parse(byte[]? data)
    {
        if (data is null) return new(StringComparer.Ordinal);
        try
        {
            return new(JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(data) ?? [], StringComparer.Ordinal);
        }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }
}
