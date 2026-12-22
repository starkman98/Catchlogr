using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Sync.Services;

/// <summary>
/// Two-way sync between the local SQLite database and the Catchlogr REST API.
/// Revisioned pending writes survive late responses regardless of clock skew.
/// </summary>
public class FishingTripSyncService : IFishingTripSyncService
{
    private readonly IFishingTripLocalRepository _localRepository;
    private readonly ISyncMetadataRepository _syncMetadata;
    private readonly IFishingTripApiClient _apiClient;
    private readonly IUploadPolicy? _policy;
    private readonly ILogger<FishingTripSyncService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="FishingTripSyncService"/>.
    /// </summary>
    public FishingTripSyncService(
        IFishingTripLocalRepository localRepository,
        ISyncMetadataRepository syncMetadata,
        IFishingTripApiClient apiClient,
        ILogger<FishingTripSyncService> logger,
        IUploadPolicy? policy = null)
    {
        _localRepository = localRepository;
        _syncMetadata = syncMetadata;
        _apiClient = apiClient;
        _logger = logger;
        _policy = policy;
    }

    /// <inheritdoc/>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("[Sync] Starting sync. BaseAddress={BaseAddress}",
            _apiClient.GetType().Name);
        var weatherRetryCandidateIds = await GetWeatherRetryCandidateIdsAsync(ct);
        await UploadDirtyTripsAsync(ct);
        await DownloadRemoteChangesAsync(ct);
        await RetryMissingWeatherAsync(weatherRetryCandidateIds, ct);
        _logger.LogInformation("[Sync] Sync complete.");
    }

    // -------------------------------------------------------------------------
    // Step 1 — Upload
    // -------------------------------------------------------------------------

    private async Task UploadDirtyTripsAsync(CancellationToken ct)
    {
        var dirtyTrips = await _localRepository.GetDirtyAsync(ct);
        _logger.LogInformation("[Sync] Upload: {Count} dirty trip(s) found.", dirtyTrips.Count);

        foreach (var trip in dirtyTrips.OrderBy(t => t.IsActive == true && !t.IsDeleted))
        {
            ct.ThrowIfCancellationRequested();
            if (await MustWaitAsync(trip, ct))
                continue;

            try
            {
                await UploadTripAsync(trip, ct);
            }
            catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
            {
                SyncFailure.RecordUpload(_policy, _logger, trip, ex);
            }
        }
    }

    private Task UploadTripAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        if (trip.IsDeleted)
            return DeleteTripOnServerAsync(trip, ct);
        return trip.ServerId is null ? UploadNewTripAsync(trip, ct) : UpdateTripOnServerAsync(trip, ct);
    }

    private async Task<bool> MustWaitAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        if (_policy?.IsRejected(trip) == true)
            return true;
        if (trip.IsDeleted || !trip.NeedsResolution)
            return false;
        if (trip.IsActive is null)
            return trip.ServerId is null; // Never turn a legacy pending create into an active trip.
        // A replayed POST may have linked a previously active trip without uploading its closure.
        return (await _localRepository.GetDirtyAsync(ct)).Any(t => t.Id != trip.Id && _policy?.IsRejected(t) != true);
    }

    private async Task UploadNewTripAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        var response = await _apiClient.CreateAsync(MapToCreateRequest(trip), ct);

        if (response is null)
            return;

        MergeCreate(trip, response);
        await _localRepository.SaveFromServerAsync(trip, ct);
    }

    private static void MergeCreate(FishingTripLocalEntity trip, FishingTripResponse response)
    {
        if (LocalIntent.KeepOnCreate(trip, response.ClientCreateId, response.LastModified))
            trip.ServerId = response.Id.ToString();
        else
            ApplyRemoteToLocal(trip, response);
    }

    private async Task UpdateTripOnServerAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        if (!Guid.TryParse(trip.ServerId, out var serverId))
            return;

        var response = await _apiClient.UpdateAsync(serverId, MapToUpdateRequest(trip), ct);

        if (response is null)
            return;

        ApplyRemoteToLocal(trip, response);
        await _localRepository.SaveFromServerAsync(trip, ct);
    }

    private async Task DeleteTripOnServerAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        if (Guid.TryParse(trip.ServerId, out var serverId))
            await _apiClient.DeleteAsync(serverId, ct);
        else if (trip.ClientCreateId is Guid key)
        {
            // A previous POST may have committed despite losing its reply and download.
            var remote = (await _apiClient.GetAllAsync(ct)).SingleOrDefault(t => t.ClientCreateId == key);
            if (remote is not null)
                await _apiClient.DeleteAsync(remote.Id, ct);
        }
        await _localRepository.PermanentlyDeleteAsync(trip.Id, ct);
    }

    // -------------------------------------------------------------------------
    // Step 2 — Download
    // -------------------------------------------------------------------------

    private async Task DownloadRemoteChangesAsync(CancellationToken ct)
    {
        var lastSync = await _syncMetadata.GetLastSyncAsync(SyncEntityType.FishingTrip, ct);

        var syncFrom = DownloadWindow.Since(lastSync);
        _logger.LogInformation("[Sync] Download: fetching trips modified since {SyncFrom}", syncFrom);

        List<FishingTripResponse> remoteTrips;
        try
        {
            remoteTrips = await _apiClient.GetModifiedSinceAsync(syncFrom, ct);
            _logger.LogInformation("[Sync] Download: received {Count} remote trip(s).", remoteTrips.Count);
        }
        catch (Exception ex) when (!SyncFailure.CanContinue(ex, ct))
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[Sync] Network error during download.");
            return;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "[Sync] Timeout during download.");
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sync] Unexpected error during download.");
            return;
        }

        if (remoteTrips.Count == 0)
            return;

        var writes = new List<FishingTripLocalEntity>();
        foreach (var remoteTrip in remoteTrips)
        {
            ct.ThrowIfCancellationRequested();
            if (await PrepareTripAsync(remoteTrip, ct) is { } row)
                writes.Add(row);
        }
        await _syncMetadata.CommitTripsAsync(writes, remoteTrips.Max(t => t.LastModified), ct);
    }

    private async Task<FishingTripLocalEntity?> PrepareTripAsync(FishingTripResponse remoteTrip, CancellationToken ct)
    {
        var existing = await _localRepository.GetByServerIdAsync(remoteTrip.Id, ct);
        if (existing is null)
        {
            if (remoteTrip.ClientCreateId is not Guid key)
                return MapToLocalEntity(remoteTrip);

            var pending = await _localRepository.GetByCreateIdAsync(key, ct);
            if (pending is null)
                return MapToLocalEntity(remoteTrip);

            MergeCreate(pending, remoteTrip);
            return pending;
        }

        if (LocalIntent.KeepOnDownload(existing, remoteTrip.LastModified))
            return null;

        ApplyRemoteToLocal(existing, remoteTrip);
        return existing;
    }

    // -------------------------------------------------------------------------
    // Step 3 — Retry missing provider weather
    // -------------------------------------------------------------------------

    private async Task<IReadOnlyList<Guid>> GetWeatherRetryCandidateIdsAsync(
        CancellationToken ct)
    {
        var localTrips = await _localRepository.GetAllAsync(ct);

        return localTrips
            .Where(IsEligibleForWeatherRetry)
            .Select(trip => Guid.Parse(trip.ServerId!))
            .Distinct()
            .ToArray();
    }

    private async Task RetryMissingWeatherAsync(
        IReadOnlyList<Guid> candidateIds,
        CancellationToken ct)
    {
        _logger.LogInformation(
            "[Sync] Weather retry: {Count} candidate trip(s) found.",
            candidateIds.Count);

        foreach (var serverId in candidateIds)
        {
            ct.ThrowIfCancellationRequested();

            var localTrip = await _localRepository.GetByServerIdAsync(serverId, ct);
            if (localTrip is null || !IsEligibleForWeatherRetry(localTrip))
                continue;

            try
            {
                var response = await _apiClient.RetryWeatherEnrichmentAsync(
                    serverId,
                    ct);

                if (response is null)
                    continue;

                ApplyRemoteToLocal(localTrip, response);
                await _localRepository.SaveFromServerAsync(localTrip, ct);
            }
            catch (Exception ex) when (!SyncFailure.CanContinue(ex, ct))
            {
                throw;
            }
            catch (Exception ex)
                when (ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "[Sync] Network error retrying weather for ServerId={ServerId}.",
                    serverId);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "[Sync] Unexpected error retrying weather for ServerId={ServerId}.",
                    serverId);
            }
        }
    }

    private static bool IsEligibleForWeatherRetry(FishingTripLocalEntity trip)
        => !trip.IsDirty
           && !trip.IsDeleted
           && trip.Latitude.HasValue
           && trip.Longitude.HasValue
           && trip.WeatherSampleTimeUtc is null
           && Guid.TryParse(trip.ServerId, out _);

    // -------------------------------------------------------------------------
    // Mapping helpers
    // -------------------------------------------------------------------------

    private static CreateFishingTripRequest MapToCreateRequest(FishingTripLocalEntity t) => new(
        t.Name,
        t.LocationName,
        t.WaterTemp,
        t.WeatherDescription,
        t.Latitude,
        t.Longitude,
        t.StartTime,
        t.EndTime,
        t.Note,
        t.ClientCreateId,
        t.IsActive,
        t.PlannedEndTime);

    private static UpdateFishingTripRequest MapToUpdateRequest(FishingTripLocalEntity t) => new(
        t.Name,
        t.LocationName,
        t.WaterTemp,
        t.WeatherDescription,
        t.Latitude,
        t.Longitude,
        t.StartTime,
        t.EndTime,
        t.Note,
        t.IsActive,
        t.PlannedEndTime);

    private static FishingTripLocalEntity MapToLocalEntity(FishingTripResponse r) => new()
    {
        ClientCreateId = r.ClientCreateId,
        ServerId = r.Id.ToString(),
        LastModifiedUtc = r.LastModified,
        IsDirty = false,
        IsDeleted = false,
        Name = r.Name,
        LocationName = r.LocationName,
        WaterTemp = r.WaterTemp,
        WeatherDescription = r.WeatherDescription,
        Latitude = r.Latitude,
        Longitude = r.Longitude,
        StartTime = r.StartTime,
        EndTime = r.EndTime,
        PlannedEndTime = r.PlannedEndTime,
        IsActive = r.IsActive,
        Note = r.Note,
        CreatedAt = r.CreatedAt,
        AirTemperatureC = r.AirTemperatureC,
        WeatherCode = r.WeatherCode,
        WindSpeedMps = r.WindSpeedMps,
        WindDirectionDegrees = r.WindDirectionDegrees,
        PressureHpa = r.PressureHpa,
        WeatherSampleTimeUtc = r.WeatherSampleTimeUtc,
        WeatherProvider = r.WeatherProvider,
        MoonPhase = r.MoonPhase
    };

    private static void ApplyRemoteToLocal(FishingTripLocalEntity local, FishingTripResponse remote)
    {
        local.ClientCreateId ??= remote.ClientCreateId;
        local.ServerId = remote.Id.ToString();
        local.Name = remote.Name;
        local.LocationName = remote.LocationName;
        local.WaterTemp = remote.WaterTemp;
        local.WeatherDescription = remote.WeatherDescription;
        local.Latitude = remote.Latitude;
        local.Longitude = remote.Longitude;
        local.StartTime = LocalIntent.PreservePrecision(local.StartTime, remote.StartTime);
        local.EndTime = LocalIntent.PreservePrecision(local.EndTime, remote.EndTime);
        local.PlannedEndTime = LocalIntent.PreservePrecision(local.PlannedEndTime, remote.PlannedEndTime);
        local.IsActive = remote.IsActive;
        local.Note = remote.Note;
        local.LastModifiedUtc = remote.LastModified;
        local.IsDirty = false;
        local.IsDeleted = false;
        local.AirTemperatureC = remote.AirTemperatureC;
        local.WeatherCode = remote.WeatherCode;
        local.WindSpeedMps = remote.WindSpeedMps;
        local.WindDirectionDegrees = remote.WindDirectionDegrees;
        local.PressureHpa = remote.PressureHpa;
        local.WeatherSampleTimeUtc = remote.WeatherSampleTimeUtc;
        local.WeatherProvider = remote.WeatherProvider;
        local.MoonPhase = remote.MoonPhase;
    }
}
