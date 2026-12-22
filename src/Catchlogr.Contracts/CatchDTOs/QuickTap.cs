using System.Text.Json;
using System.Text.Json.Serialization;

namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>An exact or grouped addition or a correction targeting one previous addition, in insertion order.</summary>
public readonly record struct QuickTap(Guid Id, DateTime? CaughtAt, Guid? UndoOf = null)
{
    /// <summary>Omit on exact taps and corrections to preserve stored replay equality.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuickBatch? Batch { get; init; }

    /// <summary>Consume one selected unit. Id is also the new catch create key.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DetailOf { get; init; }

    /// <summary>Legacy tallies have no history.</summary>
    public static QuickTap[] Read(string? history) =>
        history is null ? [] : JsonSerializer.Deserialize<QuickTap[]>(history) ?? throw new InvalidDataException();

    /// <summary>Preserve UTC ticks and array order in both databases.</summary>
    public static string? Write(QuickTap[]? taps) =>
        taps is { Length: > 0 } ? JsonSerializer.Serialize(taps) : null;
}
