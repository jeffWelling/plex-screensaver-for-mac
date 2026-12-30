using System.Globalization;
using System.Text;

namespace Montage.Core.Models;

internal static class TextFolding
{
    /// <summary>Case- and diacritic-insensitive key.</summary>
    public static string Fold(string value)
    {
        string decomposed;
        try { decomposed = value.Normalize(NormalizationForm.FormD); }
        catch (ArgumentException) { decomposed = value; } // unpaired surrogate from a server
        var result = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) result.Append(c);
        return result.ToString().ToUpperInvariant();
    }
}
