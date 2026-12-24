using Catchlogr.Application.Validators;
using Catchlogr.Application.Exceptions;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Application.Services;

/// <summary>Replay one species in insertion order. Wall-clock time never determines undo order.</summary>
public static class QuickFish
{
    /// <summary>Count live quick additions for both trip and species totals.</summary>
    public static long Count(string? history) => Count(Remaining(QuickTap.Read(history)));

    /// <summary>Count units after replay, including the remaining quantity of partial groups.</summary>
    public static long Count(IEnumerable<QuickTap> remaining) => remaining.Sum(t => (long)(t.Batch?.Quantity ?? 1));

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
        var live = new Dictionary<Guid, LinkedListNode<QuickTap>>();
        var order = new LinkedList<QuickTap>();
        foreach (var tap in taps)
        {
            RequireUnique(seen, tap.Id);
            if (tap.DetailOf.HasValue || tap.UndoOf.HasValue)
                Consume(live, order, tap);
            else
            {
                ValidateAddition(tap);
                live.Add(tap.Id, order.AddLast(tap));
            }
        }
        return new(order);
    }

    private static void RequireUnique(HashSet<Guid> seen, Guid id)
    {
        if (id == Guid.Empty || !seen.Add(id))
            throw new BusinessRuleException("Each tap requires a unique operation ID.");
    }

    private static void Consume(Dictionary<Guid, LinkedListNode<QuickTap>> live, LinkedList<QuickTap> order, QuickTap tap)
    {
        var source = Target(tap, order.Last);
        if (!live.TryGetValue(source, out var node))
            throw new BusinessRuleException("This quick fish is no longer available.");
        if (node.Value.Batch is { Quantity: > 1 } batch)
            node.Value = node.Value with { Batch = batch with { Quantity = batch.Quantity - 1 } };
        else
        {
            order.Remove(node);
            live.Remove(source);
        }
    }

    private static Guid Target(QuickTap tap, LinkedListNode<QuickTap>? newest)
    {
        if (tap is not { CaughtAt: null, Batch: null })
            throw new BusinessRuleException("A correction cannot add fish.");
        if (tap is { DetailOf: Guid detail, UndoOf: null }) return detail;
        if (tap is { UndoOf: Guid undo, DetailOf: null } && newest?.Value.Id == undo) return undo;
        throw new BusinessRuleException("Detail one available unit or undo the newest quick fish.");
    }

    private static void ValidateAddition(QuickTap tap)
    {
        if (tap.Batch is { Quantity: <= 0 } || !CatchTimingRules.Valid(tap.CaughtAt, CatchTiming.From(tap.Batch)))
            throw new BusinessRuleException("Supply an exact UTC instant or a positive group with valid timing.");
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
