using Catchlogr.Application.Exceptions;
using Catchlogr.Application.Validators;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Domain.Entities;

namespace Catchlogr.Application.Services;

/// <summary>Pair each new conversion with one validated detail, ignoring acknowledged prefixes.</summary>
internal sealed class TallyDetails(Guid owner, string name)
{
    internal List<Catch> Create(TallyDto request, SpeciesTally? previous, FishingTrip trip)
    {
        var taps = request.Taps ?? [];
        var markers = taps.Where(t => t.DetailOf.HasValue).ToDictionary(t => t.Id);
        var drafts = Drafts(request, markers);
        var additions = taps.ToDictionary(t => t.Id);
        var result = new List<Catch>();
        foreach (var tap in taps.Skip(QuickTap.Read(previous?.TapHistory).Length))
        {
            if (tap.DetailOf is not Guid source) continue;
            if (!drafts.TryGetValue(tap.Id, out var draft))
                throw new BusinessRuleException("A counted fish requires its detail.");
            Validate(draft.Fish, additions[source]);
            if (draft.Deleted) continue;
            CatchService.ValidateCatchTime(draft.Fish.CaughtAt, trip);
            var fish = CatchService.MapFromCreateToCatch(draft.Fish, request.TripId, owner);
            fish.Species = name;
            result.Add(fish);
        }
        return result;
    }

    private static Dictionary<Guid, CountedDetail> Drafts(TallyDto request, Dictionary<Guid, QuickTap> markers)
    {
        var drafts = new Dictionary<Guid, CountedDetail>();
        foreach (var draft in request.Details ?? [])
        {
            if (draft is not { Fish.ClientCreateId: Guid key })
                throw new BusinessRuleException("Supply a detail with a create key.");
            if (!markers.ContainsKey(key) || !drafts.TryAdd(key, draft))
                throw new BusinessRuleException("Supply one matching detail per selected fish.");
            if (draft.Fish.SpeciesId != request.SpeciesId || draft.Fish.CustomSpeciesId != request.CustomSpeciesId)
                throw new BusinessRuleException("Use the selected tally species.");
        }
        return drafts;
    }

    private static void Validate(CreateCatchRequest draft, QuickTap source)
    {
        var validation = new CreateCatchRequestValidator().Validate(draft);
        if (!validation.IsValid) throw new BusinessRuleException(validation.Errors[0].ErrorMessage);
        if (draft.Timing is not null && draft.Timing != CatchTiming.From(source.Batch))
            throw new BusinessRuleException("Keep the original timing or choose an exact time.");
    }
}
