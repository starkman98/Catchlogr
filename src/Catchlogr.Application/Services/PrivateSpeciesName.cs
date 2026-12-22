using System.Globalization;
using System.Text;

namespace Catchlogr.Application.Services;

/// <summary>Shared validation for offline entry and authenticated creation.</summary>
public static class PrivateSpeciesName
{
    /// <summary>Trim padding and require a visible letter without hidden formatting.</summary>
    public static string? Normalize(string? value)
    {
        var name = value?.Trim();
        if (name is not { Length: > 0 and <= 100 }) return null;
        var letters = false;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return null;
            letters |= Rune.IsLetter(rune);
        }
        return letters ? name : null;
    }
}
