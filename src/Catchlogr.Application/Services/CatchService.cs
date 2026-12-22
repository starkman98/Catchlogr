using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Application.Exceptions;
using Catchlogr.Application.Interfaces;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;
using Catchlogr.Domain.ValueObjects;

namespace Catchlogr.Application.Services;

public class CatchService : ICatchService
{
    private readonly ICatchRepository _repo;
    private readonly IFishingTripRepository _tripRepo;
    private readonly ICurrentUserContext _currentUserContext;
    private readonly CustomSpeciesService _custom;
    private readonly IPhotoService _photoService;

    /// <summary>Initializes the catch application service.</summary>
    public CatchService(
        ICatchRepository repo,
        IFishingTripRepository tripRepo,
        ICurrentUserContext currentUserContext,
        IPhotoService photoService,
        CustomSpeciesService custom)
    {
        _repo = repo;
        _tripRepo = tripRepo;
        _currentUserContext = currentUserContext;
        _photoService = photoService;
        _custom = custom;
    }

    /// <inheritdoc/>
    public async Task<CatchResponse> CreateAsync(Guid tripId, CreateCatchRequest request, CancellationToken ct = default)
    {
        var trip = await _tripRepo.GetByIdAsync(tripId, _currentUserContext.UserId, ct)
            ?? throw new NotFoundException($"Trip {tripId} not found");

        var userId = _currentUserContext.UserId;
        if (request.ClientCreateId is Guid key &&
            await _repo.FindCreateAsync(new CreateIdentity(userId, key), ct) is { } existing)
            return MapCreateResult(existing, tripId);

        ValidateCatchTime(request.CaughtAt, trip);

        var newCatch = MapFromCreateToCatch(request, tripId, userId);
        if (request.CustomSpeciesId is Guid custom)
            newCatch.Species = (await _custom.GetAsync(custom, ct)).Name;

        newCatch = await _repo.AddAsync(newCatch, ct);
        return MapCreateResult(newCatch, tripId);
    }

    private static CatchResponse MapCreateResult(Catch result, Guid tripId)
    {
        if (result.TripId != tripId)
            throw new ResourceConflictException("This catch create key belongs to a different trip.");
        return MapFromCatchToResponse(result);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var existingCatch = await _repo.GetByIdAsync(id, _currentUserContext.UserId, ct)
            ?? throw new NotFoundException($"Catch {id} not found");

        await _photoService.DeleteForCatchAsync(id, ct);
        await _repo.DeleteAsync(id, _currentUserContext.UserId, ct);
    }

    /// <inheritdoc/>
    public async Task<List<CatchResponse>> GetAllAsync(CancellationToken ct = default)
    {
        var catches = await _repo.GetAllAsync(_currentUserContext.UserId, ct);

        return catches.Select(MapFromCatchToResponse).ToList();
    }

    /// <inheritdoc/>
    public async Task<CatchResponse> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var existingCatch = await _repo.GetByIdAsync(id, _currentUserContext.UserId, ct)
            ?? throw new NotFoundException($"Catch {id} not found");

        return MapFromCatchToResponse(existingCatch);
    }

    /// <inheritdoc/>
    public async Task<List<CatchResponse>> GetByTripIdAsync(Guid tripId, CancellationToken ct = default)
    {
        var trip = await _tripRepo.GetByIdAsync(tripId, _currentUserContext.UserId, ct)
            ?? throw new NotFoundException($"Trip {tripId} not Found");

        var catches = await _repo.GetByTripIdAsync(tripId, _currentUserContext.UserId, ct);

        return catches.Select(MapFromCatchToResponse).ToList();
    }

    /// <inheritdoc/>
    public async Task<List<CatchResponse>> GetModifiedSinceAsync(DateTime since, CancellationToken ct = default)
    {
        if (since.Kind != DateTimeKind.Utc)
            since = DateTime.SpecifyKind(since, DateTimeKind.Utc);

        var modifiedCatches = await _repo.GetModifiedSinceAsync(_currentUserContext.UserId, since, ct);

        return modifiedCatches.Select(MapFromCatchToResponse).ToList();
    }

    /// <inheritdoc/>
    public async Task<CatchResponse> UpdateAsync(Guid id, UpdateCatchRequest request, CancellationToken ct = default)
    {
        var existingCatch = await _repo.GetByIdAsync(id, _currentUserContext.UserId, ct)
            ?? throw new NotFoundException($"Catch {id} not found");

        var trip = await _tripRepo.GetByIdAsync(existingCatch.TripId, _currentUserContext.UserId, ct)
            ?? throw new NotFoundException($"Trip {existingCatch.TripId} not found.");

        ValidateCatchTime(request.CaughtAt, trip);

        await ApplySpeciesAsync(existingCatch, request, ct);
        ApplyUpdate(existingCatch, request);
        await _repo.UpdateAsync(existingCatch, ct);

        return MapFromCatchToResponse(existingCatch);
    }

    // -------------------------------------------------------------------------
    // Private mapping — keeps the service methods readable
    // -------------------------------------------------------------------------

    private static CatchResponse MapFromCatchToResponse(Catch c) => new(
        c.Id,
        c.TripId,
        c.Species,
        c.Length,
        c.Weight,
        c.PhotoUrl,
        c.Note,
        c.CaughtAt,
        c.LastModified,
        c.Depth,
        c.Latitude,
        c.Longitude,
        MapFromBaitToBaitDto(c.Bait),
        c.ClientCreateId,
        c.SpeciesId,
        c.OriginalSpecies,
        c.CustomSpeciesId, CatchTiming.Read(c.TimingJson));

    private static BaitDto? MapFromBaitToBaitDto(Bait? b)
        => b is null ? null : new(
        b.Name,
        (Contracts.CatchDTOs.BaitType?)b.Type,
        b.Color,
        b.WeightGrams,
        b.LengthMm
        );

    private static Bait? MapFromBaitDtoToBait(BaitDto? dto) =>
        dto is null ? null : new(
        dto.Name,
        (Domain.Enums.BaitType?)dto.Type,
        dto.Color,
        dto.WeightGrams,
        dto.LengthMm
        );

    internal static Catch MapFromCreateToCatch(CreateCatchRequest r, Guid tripId, Guid userId) => new()
    {
        Id = Guid.NewGuid(),
        ClientCreateId = r.ClientCreateId,
        CreateUserId = r.ClientCreateId.HasValue ? userId : null,
        TripId = tripId,
        Species = r.SpeciesId is null ? r.Species : RequireFish(r.SpeciesId).Name,
        SpeciesId = r.SpeciesId,
        CustomSpeciesId = r.CustomSpeciesId,
        OriginalSpecies = r.OriginalSpecies,
        Length = r.Length,
        Weight = r.Weight,
        PhotoUrl = null,
        Note = r.Note,
        CaughtAt = r.CaughtAt,
        TimingJson = r.Timing?.Write(),
        LastModified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
        Depth = r.Depth,
        Latitude = r.Latitude,
        Longitude = r.Longitude,
        Bait = MapFromBaitDtoToBait(r.Bait)
    };

    private static void ApplyUpdate(Catch existing, UpdateCatchRequest r)
    {
        existing.Length = r.Length;
        existing.Weight = r.Weight;
        existing.Note = r.Note;
        existing.CaughtAt = r.CaughtAt;
        existing.TimingJson = r.Timing?.Write();
        existing.LastModified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
        existing.Depth = r.Depth;
        existing.Latitude = r.Latitude;
        existing.Longitude = r.Longitude;
        existing.Bait = MapFromBaitDtoToBait(r.Bait);
    }

    private static CatalogueFish RequireFish(string id)
        => FishCatalogue.Find(id) ?? throw new BusinessRuleException("Choose a species from the catalogue.");

    private async Task ApplySpeciesAsync(Catch existing, UpdateCatchRequest request, CancellationToken ct)
    {
        var identified = existing.SpeciesId is not null || existing.CustomSpeciesId is not null;
        if (request.SpeciesId is null && request.CustomSpeciesId is null)
        {
            ApplyText(existing, request.Species, identified);
            return;
        }

        // Preserve the saved label on unrelated edits, including retired identities.
        if (request.SpeciesId == existing.SpeciesId && request.CustomSpeciesId == existing.CustomSpeciesId)
            return;
        var name = request.CustomSpeciesId is Guid custom
            ? (await _custom.GetAsync(custom, ct)).Name
            : RequireFish(request.SpeciesId!).Name;
        if (!identified) PreserveOriginal(existing, request.OriginalSpecies);
        existing.SpeciesId = request.SpeciesId;
        existing.CustomSpeciesId = request.CustomSpeciesId;
        existing.Species = name;
    }

    private static void PreserveOriginal(Catch existing, string? original) =>
        existing.OriginalSpecies ??= string.IsNullOrWhiteSpace(original) ? existing.Species : original;

    private static void ApplyText(Catch existing, string text, bool identified)
    {
        // An older client can edit notes, but cannot detach or relabel an accepted ID.
        if (identified && text != existing.Species)
            throw new BusinessRuleException("Use the picker to change an identified species.");
        existing.Species = text;
    }

    internal static void ValidateCatchTime(DateTime? catchTime, FishingTrip trip)
    {
        var bounds = new TripTimeBounds(trip.StartTime, trip.EndTime);
        if (catchTime < bounds.First)
            throw new BusinessRuleException("Catch time cannot be before the trip started.");

        if (catchTime > bounds.Last)
            throw new BusinessRuleException("Catch time cannot be after the trip ended.");
    }
}
