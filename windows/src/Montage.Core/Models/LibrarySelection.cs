using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Montage.Core.Models;

/// <summary>An explicit empty selection means no libraries; it never means every library.</summary>
[JsonConverter(typeof(LibrarySelectionJsonConverter))]
public abstract record LibrarySelection
{
    private LibrarySelection() { }

    public static LibrarySelection All { get; } = new AllLibraries();

    public static LibrarySelection Selected(IEnumerable<string> ids) => new SelectedLibraries(ids);

    public bool Includes(string? id) => this switch
    {
        SelectedLibraries selected => id is not null && selected.Ids.Contains(id),
        _ => true,
    };

    public sealed record AllLibraries : LibrarySelection;

    public sealed record SelectedLibraries : LibrarySelection
    {
        public SelectedLibraries(IEnumerable<string> ids) => Ids = ids.ToFrozenSet(StringComparer.Ordinal);

        public IReadOnlySet<string> Ids { get; }

        public bool Equals(SelectedLibraries? other) => other is not null && Ids.SetEquals(other.Ids);

        public override int GetHashCode() => Ids.Aggregate(Ids.Count, (hash, id) => hash ^ StringComparer.Ordinal.GetHashCode(id));
    }
}

/// <summary>{"mode":"all"} or {"mode":"selected","ids":[...]}.</summary>
internal sealed class LibrarySelectionJsonConverter : JsonConverter<LibrarySelection>
{
    public override LibrarySelection Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String)
        {
            if (mode.GetString() == "all") return LibrarySelection.All;
            if (mode.GetString() == "selected" && root.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array
                && ids.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String))
                return LibrarySelection.Selected(ids.EnumerateArray().Select(i => i.GetString()!));
        }
        throw new JsonException("Invalid library selection.");
    }

    public override void Write(Utf8JsonWriter writer, LibrarySelection value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value is LibrarySelection.SelectedLibraries selected)
        {
            writer.WriteString("mode", "selected");
            writer.WriteStartArray("ids");
            foreach (var id in selected.Ids.Order(StringComparer.Ordinal)) writer.WriteStringValue(id);
            writer.WriteEndArray();
        }
        else writer.WriteString("mode", "all");
        writer.WriteEndObject();
    }
}
