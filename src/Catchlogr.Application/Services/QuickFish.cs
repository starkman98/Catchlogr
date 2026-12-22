using Catchlogr.Application.Exceptions;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Application.Services;

/// <summary>Replay one species in insertion order. Wall-clock time never determines undo order.</summary>
public static class QuickFish
{
    /// <summary>Count live quick additions for both trip and species totals.</summary>
    public static int Count(string? history) => Remaining(QuickTap.Read(history)).Count;

    /// <summary>Removing a tally must never hide quick fish.</summary>
    public static bool CanRemove(int quickCount) => quickCount == 0;

    /// <summary>Resolve an addition or correction. A surplus minus has no target.</summary>
    public static QuickTap? Resolve(QuickTap[] taps, Guid operation, DateTime? caughtAt)
    {
        if (operation == Guid.Empty || caughtAt is { Kind: not DateTimeKind.Utc })
            throw new BusinessRuleException("Invalid tap identity or time.");
        var live = Remaining(taps);
        if (caughtAt.HasValue) return new QuickTap(operation, caughtAt);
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
            if (tap is { CaughtAt.Kind: DateTimeKind.Utc, UndoOf: null })
                live.Push(tap);
            else if (!Undo(live, tap))
                throw new BusinessRuleException("Supply an exact UTC instant or undo the latest quick fish.");
        }
        return live;
    }

    private static bool Undo(Stack<QuickTap> live, QuickTap tap) =>
        tap.CaughtAt is null && live.TryPop(out var newest) && newest.Id == tap.UndoOf;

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
