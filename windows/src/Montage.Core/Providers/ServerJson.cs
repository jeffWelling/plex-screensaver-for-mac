using System.Globalization;
using System.Text.Json;
using Montage.Core.Networking;

namespace Montage.Core.Providers;

/// <summary>
/// Reads server responses. Unknown and absent optional fields are fine; anything else that does
/// not match is <see cref="MediaNetworkError.InvalidResponse"/>.
/// </summary>
internal static class ServerJson
{
    public static T Decode<T>(byte[] data, Func<JsonElement, T> read)
    {
        ReadOnlyMemory<byte> json = data;
        if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
        try
        {
            using var document = JsonDocument.Parse(json);
            return read(document.RootElement);
        }
        // InvalidOperationException is JsonElement's report of a wrong value kind or bad UTF-8.
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new MediaNetworkException(MediaNetworkError.InvalidResponse, innerException: error);
        }
    }

    public static JsonElement Required(JsonElement parent, string name) =>
        Optional(parent, name) ?? throw new JsonException($"Missing {name}.");

    public static JsonElement? Optional(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    public static string Text(JsonElement value) => value.GetString() ?? throw new JsonException("Unexpected null.");

    public static string String(JsonElement parent, string name) => Text(Required(parent, name));

    public static string? OptionalString(JsonElement parent, string name) =>
        Optional(parent, name) is { } value ? Text(value) : null;

    public static bool? OptionalBool(JsonElement parent, string name) => Optional(parent, name)?.GetBoolean();

    public static long Integer(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
        && number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue
            ? (long)number : throw new JsonException("Expected a whole number.");

    public static int Int32(JsonElement value) =>
        Integer(value) is var number and >= int.MinValue and <= int.MaxValue
            ? (int)number : throw new JsonException("Number out of range.");

    public static int? OptionalInt32(JsonElement parent, string name) =>
        Optional(parent, name) is { } value ? Int32(value) : null;

    /// <summary>A number, or a string holding one. Other strings count as absent.</summary>
    public static int? LenientInt32(JsonElement parent, string name)
    {
        if (Optional(parent, name) is not { } value) return null;
        if (value.ValueKind != JsonValueKind.String) return Int32(value);
        return int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number : null;
    }

    public static IReadOnlyList<T> Array<T>(JsonElement value, Func<JsonElement, T> read) =>
        value.EnumerateArray().Select(read).ToList();

    public static IReadOnlyList<T>? OptionalArray<T>(JsonElement parent, string name, Func<JsonElement, T> read) =>
        Optional(parent, name) is { } value ? Array(value, read) : null;
}
