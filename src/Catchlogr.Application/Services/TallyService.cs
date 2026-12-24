using Catchlogr.Application.Exceptions;
using Catchlogr.Application.Interfaces;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;

namespace Catchlogr.Application.Services;

/// <summary>Replay membership writes even if the outing ended before reconnect.</summary>
public sealed class TallyService(ITallyRepository tallies, IFishingTripRepository trips,
    CustomSpeciesService choices, ICurrentUserContext user)
{
    /// <summary>List the caller's memberships including removed rows.</summary>
    public async Task<IEnumerable<TallyDto>> ListAsync(CancellationToken ct) =>
        (await tallies.ListAsync(user.UserId, ct)).Select(t =>
            new TallyDto(t.Id, t.TripId, t.SpeciesId, t.CustomSpeciesId, t.Revision, t.Removed, QuickTap.Read(t.TapHistory)));

    /// <summary>Accept exact retries and newer desired states for the same immutable identity.</summary>
    public async Task<(TallyDto Tally, bool Created)> SaveAsync(Guid id, TallyDto request, CancellationToken ct)
    {
        if (id == Guid.Empty || request.Id != id)
            throw new BusinessRuleException("A matching tally ID is required.");
        if (request.Revision <= 0) throw new BusinessRuleException("A positive revision is required.");
        if (await trips.GetByIdAsync(request.TripId, user.UserId, ct) is not { } trip)
            throw new NotFoundException("Trip not found.");
        var name = await SpeciesNameAsync(request, ct);
        var change = new SpeciesTally(id, request.TripId, request.SpeciesId, request.CustomSpeciesId,
            request.Revision, request.Removed, QuickTap.Write(request.Taps));
        var current = await tallies.FindAsync(user.UserId, change, ct);
        var response = request with { Details = null };
        if (current == change) return (response, false);
        if (current is not null && Conflicts(current, change))
            throw new ResourceConflictException("The tally has changed. Refresh the trip.");
        QuickFish.Validate(request, current?.TapHistory);
        var details = new TallyDetails(user.UserId, name).Create(request, current, trip);
        await tallies.SaveAsync(change, current, ct, details);
        return (response, current is null);
    }

    private static bool Conflicts(SpeciesTally current, SpeciesTally change) =>
        current.Id != change.Id || current.Revision >= change.Revision;

    private async Task<string> SpeciesNameAsync(TallyDto request, CancellationToken ct)
    {
        if (request is { SpeciesId: null, CustomSpeciesId: Guid custom })
            return (await choices.GetAsync(custom, ct)).Name;
        if (request is { CustomSpeciesId: null, SpeciesId: string species } && FishCatalogue.Find(species) is { } fish)
            return fish.Name;
        throw new BusinessRuleException("Select one catalogue or private species.");
    }
}
