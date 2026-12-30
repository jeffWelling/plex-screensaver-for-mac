using System.Text.Json;
using Montage.Core.Imaging;
using Montage.Core.Models;

namespace Montage.Core.Settings;

/// <summary>
/// settings.json. Reads come from memory, refreshed by <see cref="Reload"/> and by every write.
/// Writes lock the file across processes, re-read it, then replace it atomically. A missing or
/// corrupt file, or a wrong-typed field, falls back to defaults. Writes throw IOException or
/// UnauthorizedAccessException when the file cannot be saved.
/// </summary>
public sealed class SettingsStore
{
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly string _lockPath;
    private Dictionary<string, JsonElement> _values = [];
    private int _updateDepth;
    private bool _changed;

    public SettingsStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "settings.json");
        _lockPath = Path.Combine(dataDirectory, "settings.lock");
        Reload();
    }

    public SettingsStore(MontageEnvironment environment) : this(environment.DataDirectory) { }

    // A person is waiting on a save, and an error there is worse than a short wait.
    internal TimeSpan SaveTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Picks up other processes' writes. Keeps the current values if the file cannot be read.</summary>
    public void Reload()
    {
        lock (_lock)
        {
            if (_updateDepth > 0) return;
            try { _values = ReadFile(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Applies several changes as one write, so other processes never see half of them.</summary>
    public void Update(Action changes)
    {
        lock (_lock)
        {
            if (_updateDepth > 0) { changes(); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var fileLock = CacheFiles.Lock(_lockPath);
            var previous = _values;
            _values = ReadFile(SaveTimeout);
            _changed = false;
            _updateDepth++;
            try
            {
                changes();
                if (_changed) WriteFile(_values);
            }
            catch
            {
                _values = previous;
                throw;
            }
            finally { _updateDepth--; }
        }
    }

    public string PlexServerUrl { get => Get("PlexServerURL", ""); set => Set("PlexServerURL", value); }
    public string PlexAccountId { get => Get("PlexAccountID", ""); set => Set("PlexAccountID", value); }
    public string PlexServerId { get => Get("PlexServerID", ""); set => Set("PlexServerID", value); }
    public IReadOnlyList<string> PlexFallbackUrls
    {
        get => Array.AsReadOnly(Get<string[]>("PlexFallbackURLs", []).Where(u => u is not null).ToArray());
        set => Set("PlexFallbackURLs", value);
    }
    public int GridRows { get => Get("GridRows", 3); set => Set("GridRows", value); }
    public int GridColumns { get => Get("GridColumns", 4); set => Set("GridColumns", value); }
    public bool GridAutoColumns { get => Get("GridAutoColumns", false); set => Set("GridAutoColumns", value); }
    public double RotationInterval { get => Get("RotationInterval", 5.0); set => SetNumber("RotationInterval", value); }
    public ArtworkFraming ArtworkFraming { get => Get("ArtworkFraming", ArtworkFraming.Fill); set => Set("ArtworkFraming", value); }
    public double TransitionDuration { get => Get("TransitionDuration", 1.0); set => SetNumber("TransitionDuration", value); }
    public LocalFolderReference? LocalFolder
    {
        get => Get("LocalFolderPath", "") is { Length: > 0 } path ? new LocalFolderReference(path) : null;
        set => Set("LocalFolderPath", value?.Path);
    }
    public string LocalFolderIdentity { get => Get("LocalFolderIdentity", ""); set => Set("LocalFolderIdentity", value); }
    public ImageSourceType ImageSource { get => Get("ImageSource", ImageSourceType.Fanart); set => Set("ImageSource", value); }
    public bool ShowTitleReveal { get => Get("ShowTitleReveal", true); set => Set("ShowTitleReveal", value); }
    public double TitleDisplayDuration { get => Get("TitleDisplayDuration", 2.0); set => SetNumber("TitleDisplayDuration", value); }
    public bool ShowVersionOverlay { get => Get("ShowVersionOverlay", false); set => Set("ShowVersionOverlay", value); }
    public bool ShowDebugHud { get => Get("ShowDebugHUD", false); set => Set("ShowDebugHUD", value); }
    public ProviderType ProviderType { get => Get("ProviderType", ProviderType.Plex); set => Set("ProviderType", value); }
    public string JellyfinServerUrl { get => Get("JellyfinServerURL", ""); set => Set("JellyfinServerURL", value); }
    public string JellyfinUsername { get => Get("JellyfinUsername", ""); set => Set("JellyfinUsername", value); }
    public string JellyfinUserId { get => Get("JellyfinUserId", ""); set => Set("JellyfinUserId", value); }

    /// <summary>Generated once and shared by every Montage process.</summary>
    public string PlexClientIdentifier => StableIdentifier("PlexClientIdentifier");
    public string JellyfinDeviceId => StableIdentifier("JellyfinDeviceId");

    public ConnectionProfile ConnectionProfile
    {
        get
        {
            lock (_lock)
                return ProviderType switch
                {
                    ProviderType.Plex => new(ProviderType.Plex, PlexServerUrl, PlexAccountId, PlexServerId),
                    ProviderType.Jellyfin => new(ProviderType.Jellyfin, JellyfinServerUrl, JellyfinUserId),
                    _ => new(ProviderType.Local, "", LocalFolderIdentity),
                };
        }
    }

    public LibrarySelection LibrarySelectionFor(ConnectionProfile profile) =>
        Get($"LibrarySelection.{profile.Namespace}", LibrarySelection.All);

    public void SaveLibrarySelection(LibrarySelection selection, ConnectionProfile profile) =>
        Set($"LibrarySelection.{profile.Namespace}", selection);

    public MediaFilter MediaFilterFor(ConnectionProfile profile) =>
        Get($"MediaFilter.{profile.Namespace}", new MediaFilter());

    public void SaveMediaFilter(MediaFilter filter, ConnectionProfile profile) =>
        Set($"MediaFilter.{profile.Namespace}", filter);

    public SaverSettings SettingsSnapshot()
    {
        lock (_lock)
        {
            var profile = ConnectionProfile;
            return new SaverSettings(GridRows, GridColumns, GridAutoColumns, RotationInterval, ImageSource,
                ShowTitleReveal, TitleDisplayDuration, LibrarySelectionFor(profile), ArtworkFraming,
                TransitionDuration, MediaFilterFor(profile));
        }
    }

    public void SaveSettings(SaverSettings settings, ConnectionProfile profile) => Update(() =>
    {
        GridRows = settings.Rows;
        GridColumns = settings.Columns;
        GridAutoColumns = settings.AutoColumns;
        RotationInterval = settings.RotationInterval;
        ImageSource = settings.ImageSource;
        ShowTitleReveal = settings.ShowTitleReveal;
        TitleDisplayDuration = settings.TitleDisplayDuration;
        ArtworkFraming = settings.ArtworkFraming;
        TransitionDuration = settings.TransitionDuration;
        SaveMediaFilter(settings.MediaFilter, profile);
        SaveLibrarySelection(settings.LibrarySelection, profile);
    });

    /// <summary>Reads the file itself, so a sign-out in another process is seen without a Reload.</summary>
    internal bool IsCredentialDisabled(string key)
    {
        lock (_lock)
        {
            var values = _values;
            if (_updateDepth == 0) values = ReadFile();
            return values.TryGetValue(TombstoneKey(key), out var value) && value.ValueKind == JsonValueKind.True;
        }
    }

    internal void SetCredentialDisabled(string key, bool disabled) =>
        Set(TombstoneKey(key), disabled ? true : (bool?)null);

    private static string TombstoneKey(string key) => $"CredentialDisabled.{key}";

    private string StableIdentifier(string key)
    {
        lock (_lock)
        {
            if (Get(key, "") is { Length: > 0 } existing) return existing;
            var result = "";
            try
            {
                Update(() =>
                {
                    result = Get(key, "");
                    if (result.Length > 0) return;
                    result = Guid.NewGuid().ToString("D").ToUpperInvariant();
                    Set(key, result);
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Still usable for this process when the settings file cannot be written.
                result = Guid.NewGuid().ToString("D").ToUpperInvariant();
                _values[key] = JsonSerializer.SerializeToElement(result);
            }
            return result;
        }
    }

    private T Get<T>(string key, T fallback)
    {
        lock (_lock)
        {
            if (!_values.TryGetValue(key, out var element)) return fallback;
            try { return element.Deserialize<T>(MontageJson.Options) ?? fallback; }
            catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException
                                          or ArgumentException or FormatException)
            {
                return fallback;
            }
        }
    }

    // JSON has no infinity or NaN; the default applies instead.
    private void SetNumber(string key, double value) => Set(key, double.IsFinite(value) ? value : (double?)null);

    private void Set<T>(string key, T value) => Update(() =>
    {
        if (value is null) _changed |= _values.Remove(key);
        else
        {
            _values[key] = JsonSerializer.SerializeToElement(value, MontageJson.Options);
            _changed = true;
        }
    });

    // Throws only when an existing file cannot be read, so a transient failure never erases settings.
    private Dictionary<string, JsonElement> ReadFile(TimeSpan? timeout = null)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (CacheFiles.Read(_path, timeout) is not { } data) return result;
        try
        {
            var text = data.AsMemory();
            if (text.Span.StartsWith("\uFEFF"u8)) text = text[3..]; // an editor's byte order mark
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in document.RootElement.EnumerateObject())
                    result[property.Name] = property.Value.Clone();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            result.Clear();
        }
        return result;
    }

    private void WriteFile(Dictionary<string, JsonElement> values)
    {
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, values, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            CacheFiles.Replace(temporary, _path, SaveTimeout);
        }
        finally
        {
            CacheFiles.TryDelete(temporary);
        }
    }
}
