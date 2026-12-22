using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>A remaining addition, distinguishable even when two timestamps match.</summary>
public sealed record DetailSource(Guid Tally, Guid Addition, string Label)
{
    internal static DetailSource For(Guid tally, QuickTap tap, int index)
    {
        var label = CatchTiming.Label(tap.CaughtAt, CatchTiming.From(tap.Batch));
        return new(tally, tap.Id, $"#{index + 1} · {label} · {tap.Batch?.Quantity ?? 1} left");
    }

    /// <inheritdoc/>
    public override string ToString() => Label;
}
