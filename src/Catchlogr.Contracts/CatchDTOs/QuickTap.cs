using System.Text.Json;

namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>An exact addition or a correction targeting one previous addition, in insertion order.</summary>
public readonly record struct QuickTap(Guid Id, DateTime? CaughtAt, Guid? UndoOf = null)
{
    /// <summary>Legacy tallies have no history.</summary>
    public static QuickTap[] Read(string? history) =>
        history is null ? [] : JsonSerializer.Deserialize<QuickTap[]>(history) ?? throw new InvalidDataException();

    /// <summary>Preserve UTC ticks and array order in both databases.</summary>
    public static string? Write(QuickTap[]? taps) =>
        taps is { Length: > 0 } ? JsonSerializer.Serialize(taps) : null;
}
