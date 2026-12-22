using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.Services.Authentication;

/// <summary>
/// Coordinates synchronization and local session cleanup during sign-out.
/// </summary>
public sealed class LogoutService : ILogoutService
{
    private readonly IFishingTripLocalRepository _tripRepository;
    private readonly ICatchLocalRepository _catchRepository;
    private readonly ISyncOrchestrator _syncOrchestrator;
    private readonly IConnectivityService _connectivity;
    private readonly IApiHealthClient _healthClient;
    private readonly ILocalDatabase _localDatabase;
    private readonly IAuthenticationService _authenticationService;
    private readonly AccountSession? _session;
    private readonly ITallyStore? _tallies;
    private readonly ICustomSpeciesStore? _choices;
    private readonly ILogger<LogoutService> _logger;

    /// <summary>Initializes a logout service with local-data and session dependencies.</summary>
    public LogoutService(
        IFishingTripLocalRepository tripRepository,
        ICatchLocalRepository catchRepository,
        ISyncOrchestrator syncOrchestrator,
        IConnectivityService connectivity,
        IApiHealthClient healthClient,
        ILocalDatabase localDatabase,
        IAuthenticationService authenticationService,
        ILogger<LogoutService> logger,
        AccountSession? session = null,
        ICustomSpeciesStore? choices = null,
        ITallyStore? tallies = null)
    {
        _tripRepository = tripRepository;
        _catchRepository = catchRepository;
        _syncOrchestrator = syncOrchestrator;
        _connectivity = connectivity;
        _healthClient = healthClient;
        _localDatabase = localDatabase;
        _authenticationService = authenticationService;
        _logger = logger;
        _session = session;
        _choices = choices;
        _tallies = tallies;
    }

    /// <inheritdoc/>
    public Task<LogoutPreparationResult> PrepareAsync(CancellationToken ct = default)
        => _session?.RunAsync(PrepareCoreAsync, ct) ?? PrepareCoreAsync(ct);

    private async Task<LogoutPreparationResult> PrepareCoreAsync(CancellationToken ct)
    {
        var pendingCount = await CountPendingChangesAsync(ct);
        if (pendingCount == 0)
            return new(LogoutPreparationStatus.Ready, 0);

        if (!_connectivity.IsInternetAvailable ||
            !await _healthClient.IsHealthyAsync(ct))
        {
            return new(
                LogoutPreparationStatus.PendingChangesOffline,
                pendingCount);
        }

        try
        {
            await _syncOrchestrator.SyncAsync(ct);
            pendingCount = await CountPendingChangesAsync(ct);
            return pendingCount == 0
                ? new(LogoutPreparationStatus.Ready, 0)
                : new(
                    LogoutPreparationStatus.PendingChangesSyncFailed,
                    pendingCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or
            TaskCanceledException or
            TimeoutException)
        {
            _logger.LogWarning(
                exception,
                "Unable to synchronize pending changes before sign-out.");
            return new(
                LogoutPreparationStatus.PendingChangesSyncFailed,
                pendingCount);
        }
    }

    /// <inheritdoc/>
    public async Task CompleteAsync(CancellationToken ct = default)
    {
        if (_session is not null)
            await _session.Credentials.WaitAsync(ct);
        try
        {
            await _localDatabase.CloseAsync(ct);
        }
        finally
        {
            try { _authenticationService.Logout(); }
            finally { _session?.Credentials.Release(); }
        }
    }

    private async Task<int> CountPendingChangesAsync(CancellationToken ct)
    {
        var trips = await _tripRepository.GetDirtyAsync(ct);
        var catches = await _catchRepository.GetDirtyAsync(ct);
        var tallyCount = _tallies is null ? 0 : (await _tallies.PendingAsync(ct)).Count;
        return trips.Count + catches.Count + tallyCount + (_choices is null ? 0 : (await _choices.PendingAsync(ct)).Count);
    }
}
