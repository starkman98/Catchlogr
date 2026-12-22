using Catchlogr.Application.Exceptions;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Application.Services;

/// <summary>Replay one species in insertion order. Wall-clock time never determines undo order.</summary>
public static class QuickFish
{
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
        if (Remaining(taps).Count > 0 && request.Removed)
            throw new BusinessRuleException("Undo quick fish before removing the tally.");
    }
}
