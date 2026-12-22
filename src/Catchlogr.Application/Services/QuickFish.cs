using Catchlogr.Application.Exceptions;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Application.Services;

/// <summary>Replay one species in insertion order. Wall-clock time never determines undo order.</summary>
public static class QuickFish
{
    /// <summary>Count live quick additions for both trip and species totals.</summary>
    public static long Count(string? history) => Remaining(QuickTap.Read(history)).Sum(t => (long)(t.Batch?.Quantity ?? 1));

    /// <summary>Removing a tally must never hide quick fish.</summary>
    public static bool CanRemove(long quickCount) => quickCount == 0;

    /// <summary>Resolve an addition or correction. A surplus minus has no target.</summary>
    public static QuickTap? Resolve(QuickTap[] taps, Guid operation, DateTime? caughtAt, QuickBatch? batch = null)
    {
        if (operation == Guid.Empty)
            throw new BusinessRuleException("Invalid tap identity.");
        var live = Remaining(taps);
        if (caughtAt.HasValue || batch is not null)
        {
            var addition = new QuickTap(operation, caughtAt) { Batch = batch };
            ValidateAddition(addition);
            return addition;
        }
        return live.TryPeek(out var latest) ? new QuickTap(operation, null, latest.Id) : null;
    }

    /// <summary>Return the remaining additions, newest first, rejecting invalid corrections.</summary>
    public static Stack<QuickTap> Remaining(IEnumerable<QuickTap> taps)
    {
        var seen = new HashSet<Guid>();
        var live = new Stack<QuickTap>();
        foreach (var tap in taps)
        {
            if (tap.Id == Guid.Empty || !seen.Add(tap.Id))
                throw new BusinessRuleException("Each tap requires a unique operation ID.");
            if (tap.UndoOf.HasValue) Undo(live, tap);
            else
            {
                ValidateAddition(tap);
                live.Push(tap);
            }
        }
        return live;
    }

    private static void ValidateAddition(QuickTap tap)
    {
        if (tap is { CaughtAt.Kind: DateTimeKind.Utc, Batch: null }) return;
        if (tap.CaughtAt.HasValue || tap.Batch is not { Quantity: > 0 } batch)
            throw new BusinessRuleException("Supply an exact UTC instant or a positive group quantity.");
        ValidateTiming(batch);
    }

    private static void ValidateTiming(QuickBatch batch)
    {
        if (batch is { Precision: QuickBatch.Unknown, FromUtc: null, ToUtc: null }) return;
        if (batch is { Precision: QuickBatch.Approximate, FromUtc.Kind: DateTimeKind.Utc, ToUtc.Kind: DateTimeKind.Utc }
            && batch.FromUtc < batch.ToUtc) return;
        throw new BusinessRuleException("Choose unknown timing or supply an increasing UTC interval.");
    }

    private static void Undo(Stack<QuickTap> live, QuickTap tap)
    {
        if (tap.CaughtAt.HasValue || tap.Batch is not null)
            throw new BusinessRuleException("An undo cannot add fish.");
        if (!live.TryPop(out var newest) || newest.Id != tap.UndoOf)
            throw new BusinessRuleException("Undo the newest remaining quick fish.");
        if (newest.Batch is { Quantity: > 1 } batch)
            live.Push(newest with { Batch = batch with { Quantity = batch.Quantity - 1 } });
    }

    /// <summary>Membership changes cannot discard or rewrite existing operations.</summary>
    public static void Validate(TallyDto request, string? previous)
    {
        var taps = request.Taps ?? [];
        if (!taps.AsSpan().StartsWith(QuickTap.Read(previous)))
            throw new ResourceConflictException("The tally history has changed. Refresh the trip.");
        if (!CanRemove(Remaining(taps).Count) && request.Removed)
            throw new BusinessRuleException("Undo quick fish before removing the tally.");
    }
}
