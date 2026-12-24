using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Application.Validators;

/// <summary>Timing rules shared by quick additions, catch requests and SQLite writes.</summary>
public static class CatchTimingRules
{
    /// <summary>Exactly one timing representation is required.</summary>
    public static bool Valid(DateTime? instant, CatchTiming? timing) => timing switch
    {
        null => instant is { Kind: DateTimeKind.Utc } && instant != DateTime.MinValue,
        { Precision: QuickBatch.Unknown, FromUtc: null, ToUtc: null } => instant is null,
        { Precision: QuickBatch.Approximate, FromUtc.Kind: DateTimeKind.Utc, ToUtc.Kind: DateTimeKind.Utc }
            => instant is null && timing.FromUtc < timing.ToUtc,
        _ => false
    };
}
