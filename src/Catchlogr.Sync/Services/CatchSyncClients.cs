using Catchlogr.Sync.Abstractions;

namespace Catchlogr.Sync.Services;

/// <summary>Remote endpoints used to synchronize catches, their photos and parent trip bounds.</summary>
public sealed record CatchSyncClients(ICatchApiClient Catches, IPhotoApiClient Photos, IFishingTripApiClient Trips);
