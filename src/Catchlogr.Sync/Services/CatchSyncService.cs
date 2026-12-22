using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Sync.Services;

/// <summary>
/// Two-way sync between the local SQLite database and the Catchlogr REST API.
/// Revisioned pending writes survive late responses regardless of clock skew.
/// </summary>
public class CatchSyncService : ICatchSyncService
{
    private readonly CustomSpeciesSync? _custom;
    private HashSet<Guid> _confirmed = [];
    private readonly TripWindow _tripWindow;
    private readonly ICatchLocalRepository _localRepository;
    private readonly IFishingTripLocalRepository _tripRepository;
    private readonly ISyncMetadataRepository _syncMetadata;
    private readonly ICatchApiClient _apiClient;
    private readonly IPhotoApiClient _photoApiClient;
    private readonly IUploadPolicy? _policy;
    private readonly ILogger<CatchSyncService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="CatchSyncService"/>.
    /// </summary>
    public CatchSyncService(
        ICatchLocalRepository localRepository,
        IFishingTripLocalRepository tripRepository,
        ISyncMetadataRepository syncMetadata,
        ICatchApiClient apiClient,
        IPhotoApiClient photoApiClient,
        ILogger<CatchSyncService> logger,
        IFishingTripApiClient tripApi,
        IUploadPolicy? policy = null,
        CustomSpeciesSync? custom = null)
    {
        _custom = custom;
        _tripWindow = new(tripRepository, tripApi, logger, policy);
        _localRepository = localRepository;
        _tripRepository = tripRepository;
        _syncMetadata = syncMetadata;
        _apiClient = apiClient;
        _photoApiClient = photoApiClient;
        _logger = logger;
        _policy = policy;
    }

    /// <inheritdoc/>
    public CatchRefreshResult LastRefresh { get; private set; }

    /// <inheritdoc/>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("[Sync] Starting catch sync using {ApiClient}.", _apiClient.GetType().Name);
        if (_custom is not null) _confirmed = await _custom.ReconcileAsync(ct);
        await UploadDirtyCatchesAsync(ct);
        var download = await DownloadRemoteChangesAsync(ct);
        LastRefresh = _custom?.RefreshFailed == true ? CatchRefreshResult.MissingSpecies : download;
        _logger.LogInformation("[Sync] Catch sync complete.");
    }

    private bool WaitingForSpecies(CatchLocalEntity fish) =>
        !fish.IsDeleted && fish.CustomSpeciesId is Guid id && !_confirmed.Contains(id);

    private async Task UploadDirtyCatchesAsync(CancellationToken ct)
    {
        var dirtyCatches = await _localRepository.GetDirtyAsync(ct);
        _logger.LogInformation("[Sync] Upload: {Count} dirty catch(es) found.", dirtyCatches.Count);

        foreach (var dirtyCatch in dirtyCatches)
        {
            ct.ThrowIfCancellationRequested();
            if (WaitingForSpecies(dirtyCatch))
                continue;
            if (_policy?.IsRejected(dirtyCatch) == true || !await _tripWindow.PrepareAsync(dirtyCatch, ct))
                continue;

            try
            {
                if (dirtyCatch.IsDeleted)
                {
                    _logger.LogInformation("[Sync] Deleting catch ServerId={ServerId}", dirtyCatch.ServerId);
                    await DeleteCatchOnServerAsync(dirtyCatch, ct);
                }
                else if (dirtyCatch.ServerId is null)
                {
                    _logger.LogInformation("[Sync] Uploading new catch LocalId={Id}", dirtyCatch.Id);
                    await UploadNewCatchAsync(dirtyCatch, ct);
                }
                else
                {
                    _logger.LogInformation("[Sync] Updating catch ServerId={ServerId}", dirtyCatch.ServerId);
                    await UpdateCatchOnServerAsync(dirtyCatch, ct);
                }
            }
            catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
            {
                SyncFailure.RecordUpload(_policy, _logger, dirtyCatch, ex);
            }
        }
    }

    private async Task UploadNewCatchAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        var fishingTripServerId = await GetFishingTripServerIdAsync(localCatch, ct);
        if (fishingTripServerId is null)
        {
            _logger.LogInformation(
                "[Sync] Skipping catch LocalId={Id}; parent trip LocalId={FishingTripLocalId} has not synced yet.",
                localCatch.Id,
                localCatch.FishingTripLocalId);
            return;
        }

        var response = await _apiClient.CreateAsync(
            fishingTripServerId.Value,
            MapToCreateRequest(localCatch, null),
            ct);
        if (response is null)
            return;

        var trip = await _tripRepository.GetByServerIdAsync(response.FishingTripId, ct);
        if (trip is null)
            return;

        if (MissingIdentity(localCatch, response) ||
            LocalIntent.KeepOnCreate(localCatch, response.ClientCreateId, response.LastModifiedAt))
        {
            LinkCreate(localCatch, response);
            await _localRepository.SaveFromServerAsync(localCatch, ct);
            return;
        }

        ApplyRemoteToLocal(localCatch, response, trip);
        await FinishCreateAsync(localCatch, ct);
    }

    private async Task FinishCreateAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        if (localCatch.IsPhotoUploadPending)
        {
            localCatch.IsDirty = true;
            if (!await _localRepository.SaveFromServerAsync(localCatch, ct))
                return;
        }
        if (await UploadPhotoIfNeededAsync(localCatch, ct))
            await CompletePhotoSyncAsync(localCatch, ct);
    }

    private async Task UpdateCatchOnServerAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        if (!Guid.TryParse(localCatch.ServerId, out var serverId))
            return;

        if (!await UploadPhotoIfNeededAsync(localCatch, ct))
            return;
        var response = await _apiClient.UpdateAsync(
            serverId,
            MapToUpdateRequest(localCatch, localCatch.PhotoUrl),
            ct);
        if (response is null)
            return;

        var trip = await _tripRepository.GetByServerIdAsync(response.FishingTripId, ct);
        if (trip is null)
            return;

        if (MissingIdentity(localCatch, response))
            throw new InvalidOperationException("The server did not confirm the species identity.");

        ApplyRemoteToLocal(localCatch, response, trip);
        await CompletePhotoSyncAsync(localCatch, ct);
    }

    private async Task DeleteCatchOnServerAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        if (!await ResolveDeletionAsync(localCatch, ct))
            return;

        await DeleteRemotePhotosAsync(localCatch, ct);
        if (Guid.TryParse(localCatch.ServerId, out var serverId))
            await _apiClient.DeleteAsync(serverId, ct);
        await _localRepository.PermanentlyDeleteAsync(localCatch.Id, ct);
    }

    private async Task<bool> ResolveDeletionAsync(CatchLocalEntity fish, CancellationToken ct)
    {
        if (fish.ServerId is not null || fish.ClientCreateId is not Guid key)
            return true;

        var remote = (await _apiClient.GetAllAsync(ct)).SingleOrDefault(c => c.ClientCreateId == key);
        if (remote is null)
            return true;
        if (remote.FishingTripId != await GetFishingTripServerIdAsync(fish, ct))
            return false;

        fish.ServerId = remote.Id.ToString();
        fish.PhotoUrl = remote.PhotoUrl;
        return true;
    }

    private async Task<CatchRefreshResult> DownloadRemoteChangesAsync(CancellationToken ct)
    {
        var lastSync = await _syncMetadata.GetLastSyncAsync(SyncEntityType.Catch, ct);
        var syncFrom = DownloadWindow.Since(lastSync);
        _logger.LogInformation("[Sync] Download: fetching catches modified since {SyncFrom}.", syncFrom);

        List<CatchResponse> remoteCatches;
        try
        {
            remoteCatches = await _apiClient.GetModifiedSinceAsync(syncFrom, ct);
            _logger.LogInformation("[Sync] Download: received {Count} remote catch(es).", remoteCatches.Count);
        }
        catch (Exception ex) when (!SyncFailure.CanContinue(ex, ct))
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[Sync] Network error during catch download.");
            return CatchRefreshResult.Deferred;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "[Sync] Timeout during catch download.");
            return CatchRefreshResult.Deferred;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sync] Unexpected error during catch download.");
            return CatchRefreshResult.Deferred;
        }

        return remoteCatches.Count == 0
            ? CatchRefreshResult.Complete
            : await CommitDownloadAsync(remoteCatches, ct);
    }

    private async Task<CatchRefreshResult> CommitDownloadAsync(List<CatchResponse> remoteCatches, CancellationToken ct)
    {
        var writes = new List<CatchLocalEntity>();
        foreach (var remoteCatch in remoteCatches)
        {
            ct.ThrowIfCancellationRequested();
            var trip = await FindLiveParentAsync(remoteCatch.FishingTripId, ct);
            if (trip is null)
                return CatchRefreshResult.Deferred;

            var existing = await FindCatchAsync(remoteCatch, ct);
            if (!CanApplySpeciesIdentity(existing, remoteCatch))
            {
                _logger.LogWarning("[Sync] Deferring catch download with missing species identity.");
                return remoteCatch.CustomSpeciesId is null ? CatchRefreshResult.Deferred : CatchRefreshResult.MissingSpecies;
            }
            if (!await CanUseParentAsync(existing, remoteCatch, trip.Id, ct))
            {
                _logger.LogWarning("[Sync] Deferring catch download due to conflicting parent.");
                return CatchRefreshResult.Deferred;
            }
            if (await PrepareCatchAsync(existing, remoteCatch, trip, ct) is { } row)
                writes.Add(row);
        }

        await _syncMetadata.CommitCatchesAsync(writes, remoteCatches.Max(c => c.LastModifiedAt), ct);
        return CatchRefreshResult.Complete;
    }

    private async Task<bool> CanUseParentAsync(CatchLocalEntity? existing, CatchResponse remote,
        int parentId, CancellationToken ct)
    {
        if (existing is null || existing.FishingTripLocalId == parentId)
            return true;

        // A replayed trip can have a new SQLite ID. Never move a pending or ambiguous catch.
        if (existing is not { IsDirty: false, IsDeleted: false, IsPhotoRemovalPending: not true })
            return false;
        if (HasPendingPhotoWork(existing))
            return false;
        if (existing.ServerId != remote.Id.ToString() || existing.FishingTripServerId != remote.FishingTripId.ToString())
            return false;

        return !await _tripRepository.ContainsAsync(existing.FishingTripLocalId, ct);
    }

    private async Task<FishingTripLocalEntity?> FindLiveParentAsync(Guid id, CancellationToken ct)
    {
        var trip = await _tripRepository.GetByServerIdAsync(id, ct);
        if (trip is { IsDeleted: false })
            return trip;

        _logger.LogWarning("[Sync] Deferring catch download until its parent is available.");
        if (trip is null)
            await _syncMetadata.ReplayTripsAsync(ct);
        return null;
    }

    private async Task<CatchLocalEntity?> PrepareCatchAsync(CatchLocalEntity? existing,
        CatchResponse remoteCatch, FishingTripLocalEntity localTrip, CancellationToken ct)
    {
        if (existing is null)
        {
            var added = MapToLocalEntity(remoteCatch, localTrip);
            added.LocalPhotoPath = await DownloadPhotoIfAvailableAsync(remoteCatch.PhotoUrl, ct);
            return added;
        }

        if (KeepLocalChanges(existing, remoteCatch))
        {
            if (existing.ServerId is not null)
                return null;
            LinkCreate(existing, remoteCatch);
            return existing;
        }

        await ApplyDownloadAsync(existing, remoteCatch, localTrip, ct);
        return existing;
    }

    private async Task<CatchLocalEntity?> FindCatchAsync(CatchResponse remote, CancellationToken ct)
    {
        var existing = await _localRepository.GetByServerIdAsync(remote.Id, ct);
        if (existing is null && remote.ClientCreateId is Guid key)
            return await _localRepository.GetByCreateIdAsync(key, ct);
        return existing;
    }

    private static bool HasPendingPhotoWork(CatchLocalEntity existing)
        => existing.IsPhotoUploadPending || existing.PhotoUrlPendingDeletion is not null;

    private static bool KeepLocalChanges(CatchLocalEntity existing, CatchResponse remote)
        => HasPendingPhotoWork(existing) || LocalIntent.KeepOnDownload(existing, remote.LastModifiedAt);

    private bool CanApplySpeciesIdentity(CatchLocalEntity? existing, CatchResponse remote)
    {
        if (remote.CustomSpeciesId is Guid id)
            return remote.SpeciesId is null && _confirmed.Contains(id);
        return remote.SpeciesId is not null || existing is not { IsDirty: false }
            || (existing.SpeciesId is null && existing.CustomSpeciesId is null);
    }

    private static bool MissingIdentity(CatchLocalEntity local, CatchResponse remote)
        => (local.SpeciesId is not null || local.CustomSpeciesId is not null) &&
           (remote.SpeciesId != local.SpeciesId || remote.CustomSpeciesId != local.CustomSpeciesId);

    private static void LinkCreate(CatchLocalEntity local, CatchResponse remote)
    {
        local.ServerId = remote.Id.ToString();
        local.FishingTripServerId = remote.FishingTripId.ToString();
    }

    private async Task ApplyDownloadAsync(CatchLocalEntity existing, CatchResponse remoteCatch,
        FishingTripLocalEntity localTrip, CancellationToken ct)
    {
        var photoChanged = !string.Equals(
            existing.PhotoUrl,
            remoteCatch.PhotoUrl,
            StringComparison.Ordinal);
        ApplyRemoteToLocal(existing, remoteCatch, localTrip);
        if (photoChanged || (
            !string.IsNullOrWhiteSpace(remoteCatch.PhotoUrl) &&
            string.IsNullOrWhiteSpace(existing.LocalPhotoPath)))
        {
            existing.LocalPhotoPath = await DownloadPhotoIfAvailableAsync(
                remoteCatch.PhotoUrl,
                ct);
        }
        existing.IsPhotoUploadPending = false;
        existing.PhotoUrlPendingDeletion = null;
    }

    private static CreateCatchRequest MapToCreateRequest(CatchLocalEntity c, string? photoUrl) => new(
        c.Species,
        c.Length,
        c.Weight,
        photoUrl,
        c.Note,
        c.CaughtAt,
        c.Depth,
        c.Latitude,
        c.Longitude,
        MapToBaitDto(c),
        c.ClientCreateId, c.SpeciesId, c.OriginalSpecies, c.CustomSpeciesId);

    private static UpdateCatchRequest MapToUpdateRequest(CatchLocalEntity c, string? photoUrl) => new(
        c.Species,
        c.Length,
        c.Weight,
        photoUrl,
        c.Note,
        c.CaughtAt,
        c.Depth,
        c.Latitude,
        c.Longitude,
        MapToBaitDto(c), c.SpeciesId, c.OriginalSpecies, c.CustomSpeciesId);

    private static CatchLocalEntity MapToLocalEntity(CatchResponse r, FishingTripLocalEntity trip) => new()
    {
        ClientCreateId = r.ClientCreateId,
        ServerId = r.Id.ToString(),
        FishingTripLocalId = trip.Id,
        FishingTripServerId = r.FishingTripId.ToString(),
        LastModifiedUtc = r.LastModifiedAt,
        IsDirty = false,
        IsDeleted = false,
        Species = r.Species,
        SpeciesId = r.SpeciesId,
        CustomSpeciesId = r.CustomSpeciesId,
        OriginalSpecies = r.OriginalSpecies,
        Length = r.Length,
        Weight = r.Weight,
        PhotoUrl = r.PhotoUrl,
        Note = r.Note,
        CaughtAt = r.CaughtAt,
        Depth = r.Depth,
        Latitude = r.Latitude,
        Longitude = r.Longitude,
        BaitName = r.Bait?.Name,
        BaitType = r.Bait?.Type.ToString(),
        BaitColor = r.Bait?.Color,
        BaitWeightGrams = r.Bait?.WeightGrams,
        BaitLengthMm = r.Bait?.LengthMm
    };

    private static void ApplyRemoteToLocal(
        CatchLocalEntity local,
        CatchResponse remote,
        FishingTripLocalEntity trip)
    {
        if (!local.IsPhotoUploadPending
            && !string.Equals(local.PhotoUrl, remote.PhotoUrl, StringComparison.Ordinal))
        {
            local.LocalPhotoPath = null;
        }

        local.ClientCreateId ??= remote.ClientCreateId;
        local.ServerId = remote.Id.ToString();
        local.FishingTripLocalId = trip.Id;
        local.FishingTripServerId = remote.FishingTripId.ToString();
        local.Species = remote.Species;
        local.SpeciesId = remote.SpeciesId;
        local.CustomSpeciesId = remote.CustomSpeciesId;
        local.OriginalSpecies = remote.OriginalSpecies;
        local.Length = remote.Length;
        local.Weight = remote.Weight;
        ApplyPhotoReference(local, remote.PhotoUrl);
        local.Note = remote.Note;
        local.CaughtAt = LocalIntent.PreservePrecision(local.CaughtAt, remote.CaughtAt);
        local.Depth = remote.Depth;
        local.Latitude = remote.Latitude;
        local.Longitude = remote.Longitude;
        local.BaitName = remote.Bait?.Name;
        local.BaitType = remote.Bait?.Type.ToString();
        local.BaitColor = remote.Bait?.Color;
        local.BaitWeightGrams = remote.Bait?.WeightGrams;
        local.BaitLengthMm = remote.Bait?.LengthMm;
        local.LastModifiedUtc = remote.LastModifiedAt;
        local.IsDirty = false;
        local.IsDeleted = false;
    }

    private static void ApplyPhotoReference(CatchLocalEntity local, string? photoUrl)
    {
        // PUT returns the current attachment, including an upload whose reply was lost.
        if (local.IsPhotoRemovalPending == true)
        {
            local.PhotoUrlPendingDeletion = photoUrl ?? local.PhotoUrlPendingDeletion;
            local.PhotoUrl = null;
            local.IsPhotoRemovalPending = null;
            return;
        }
        local.PhotoUrl = photoUrl;
    }

    private async Task<bool> UploadPhotoIfNeededAsync(
        CatchLocalEntity localCatch,
        CancellationToken ct)
    {
        if (!localCatch.IsPhotoUploadPending)
            return true;

        if (string.IsNullOrWhiteSpace(localCatch.LocalPhotoPath))
            return false;

        _logger.LogInformation("[Sync] Uploading photo for catch LocalId={Id}.", localCatch.Id);
        if (!Guid.TryParse(localCatch.ServerId, out var catchId))
            return false;

        var uploadedUrl = await _photoApiClient.UploadAsync(
            catchId,
            localCatch.LocalPhotoPath,
            ct);

        // Persist the URL before syncing the catch. If the following catch request fails,
        // the next sync reuses this upload instead of creating an orphaned duplicate.
        localCatch.PhotoUrl = uploadedUrl;
        localCatch.IsPhotoUploadPending = false;
        return await _localRepository.SavePhotoUploadAsync(localCatch, ct);
    }

    private async Task<string?> DownloadPhotoIfAvailableAsync(
        string? photoUrl,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(photoUrl))
            return null;

        try
        {
            return await _photoApiClient.DownloadAsync(photoUrl, ct);
        }
        catch (HttpRequestException exception) when (SyncFailure.CanContinue(exception, ct))
        {
            _logger.LogWarning(
                exception,
                "Unable to cache a private catch photo for offline display.");
            return null;
        }
    }

    private async Task CompletePhotoSyncAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        localCatch.IsPhotoUploadPending = false;
        localCatch.IsDirty = !string.IsNullOrWhiteSpace(localCatch.PhotoUrlPendingDeletion);
        if (!await _localRepository.SaveFromServerAsync(localCatch, ct) ||
            string.IsNullOrWhiteSpace(localCatch.PhotoUrlPendingDeletion))
            return;

        await _photoApiClient.DeleteAsync(localCatch.PhotoUrlPendingDeletion, ct);
        if (localCatch.PhotoUrl == localCatch.PhotoUrlPendingDeletion)
            localCatch.PhotoUrl = null;
        localCatch.PhotoUrlPendingDeletion = null;
        localCatch.IsDirty = false;
        await _localRepository.SaveFromServerAsync(localCatch, ct);
    }

    private async Task DeleteRemotePhotosAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        var photoUrls = new[] { localCatch.PhotoUrl, localCatch.PhotoUrlPendingDeletion }
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.Ordinal);

        foreach (var photoUrl in photoUrls)
            await _photoApiClient.DeleteAsync(photoUrl!, ct);
    }

    private async Task<Guid?> GetFishingTripServerIdAsync(CatchLocalEntity localCatch, CancellationToken ct)
    {
        if (Guid.TryParse(localCatch.FishingTripServerId, out var existingServerId))
            return existingServerId;

        var trip = await _tripRepository.GetByIdAsync(localCatch.FishingTripLocalId, ct);
        if (trip is null || !Guid.TryParse(trip.ServerId, out var tripServerId))
            return null;

        return tripServerId;
    }

    private static BaitDto? MapToBaitDto(CatchLocalEntity c)
    {
        if (string.IsNullOrWhiteSpace(c.BaitName)
            && string.IsNullOrWhiteSpace(c.BaitType)
            && string.IsNullOrWhiteSpace(c.BaitColor)
            && c.BaitWeightGrams is null
            && c.BaitLengthMm is null)
        {
            return null;
        }

        BaitType? baitType = null;

        if (!string.IsNullOrWhiteSpace(c.BaitType)
            && Enum.TryParse<BaitType>(c.BaitType, ignoreCase: true, out var parsed))
        {
            baitType = parsed;
        }

        return new BaitDto(
            c.BaitName ?? string.Empty,
            baitType,
            c.BaitColor,
            c.BaitWeightGrams,
            c.BaitLengthMm);
    }
}
