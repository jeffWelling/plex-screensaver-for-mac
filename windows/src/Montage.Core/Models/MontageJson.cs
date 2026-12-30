using System.Text.Json;
using System.Text.Json.Serialization;

namespace Montage.Core.Models;

/// <summary>Serializer settings for everything Montage persists.</summary>
public static class MontageJson
{
    public static JsonSerializerOptions Options { get; } = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

/// <summary>Writes enum values and enum dictionary keys as camelCase strings.</summary>
public sealed class CamelCaseEnumConverter<T> : JsonStringEnumConverter<T> where T : struct, Enum
{
    public CamelCaseEnumConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}
