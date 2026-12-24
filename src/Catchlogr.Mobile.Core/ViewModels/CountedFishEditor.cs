using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Entities;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Resolve a selected addition and serialize its save with other tally operations.</summary>
public sealed class CountedFishEditor(ITallyStore tallies, TripRefresh refresh, ICustomSpeciesStore choices)
{
    internal async Task<CatchLocalEntity?> SourceAsync(int trip, Guid tally, Guid source, CancellationToken ct)
    {
        if (source == Guid.Empty || tally == Guid.Empty) return null;
        var rows = await tallies.ListAsync(trip, ct);
        ct.ThrowIfCancellationRequested();
        var row = rows.SingleOrDefault(r => r.ClientCreateId == tally);
        if (row is null) return null;
        var tap = QuickFish.Remaining(QuickTap.Read(row.TapHistory)).SingleOrDefault(t => t.Id == source);
        if (tap.Id == Guid.Empty) return null;
        var name = row.CustomSpeciesId is Guid custom
            ? (await choices.ListAsync(ct)).Single(c => c.Id == custom).Name
            : FishCatalogue.Find(row.SpeciesId!)!.Name;
        return new()
        {
            FishingTripLocalId = trip, Species = name, SpeciesId = row.SpeciesId, CustomSpeciesId = row.CustomSpeciesId,
            DetailOf = source, CaughtAt = tap.CaughtAt, TimingJson = CatchTiming.From(tap.Batch)?.Write()
        };
    }

    internal Task AttachAsync(object? scope, CatchLocalEntity fish, CancellationToken ct)
    {
        var key = new TallyKey(fish.FishingTripLocalId, fish.SpeciesId, fish.CustomSpeciesId);
        return SaveAsync(scope, key.TripId, token => tallies.AttachAsync(scope!, key, fish, token), ct);
    }

    internal async Task SaveAsync(object? scope, int trip, Func<CancellationToken, Task> write, CancellationToken ct)
    {
        if (scope is null || scope != choices.Scope)
            throw new TripValidationException("Reopen the trip.");
        if (refresh.Owner?.Taps is not { } queue || !queue.AcceptsInput(trip))
            throw new TripValidationException("This trip is closing.");
        var saved = false;
        await queue.WriteAsync(trip, async lifetime =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
            if (scope != choices.Scope) return;
            await write(linked.Token);
            saved = true;
        });
        if (!saved || scope != choices.Scope) throw new TripValidationException("Reopen the trip.");
    }
}
