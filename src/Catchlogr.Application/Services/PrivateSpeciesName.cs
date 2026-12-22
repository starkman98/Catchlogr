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
            // Hangul fillers have Unicode category Lo but display as blank space.
            letters |= Rune.IsLetter(rune) && rune.Value is not (0x115F or 0x1160 or 0x3164 or 0xFFA0);
        }
        return letters ? name : null;
    }
}
