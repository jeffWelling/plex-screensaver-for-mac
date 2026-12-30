namespace Montage.Core.Models;

/// <summary>Records compare collection members by reference, so they use these instead.</summary>
internal static class ValueEquality
{
    public static bool Sequence<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        a is null || b is null ? ReferenceEquals(a, b) : a.SequenceEqual(b);

    public static int SequenceHash<T>(IReadOnlyList<T>? values)
    {
        if (values is null) return -1;
        var hash = new HashCode();
        foreach (var value in values) hash.Add(value);
        return hash.ToHashCode();
    }

    public static IReadOnlyList<string>? Copy(IReadOnlyList<string>? values) =>
        values is null ? null : Array.AsReadOnly(values.Where(v => v is not null).ToArray());
}
