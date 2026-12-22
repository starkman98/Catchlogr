using Catchlogr.Mobile.Core.Configuration;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.Messaging;
using SQLite;

namespace Catchlogr.Mobile.Core.Data;

/// <summary>
/// Manages the local SQLite database connection and table initialization.
/// Registered as a singleton — one instance for the entire app lifetime.
/// </summary>
public sealed class LocalDatabase : ILocalDatabase
{
    private readonly DatabaseSettings _settings;
    private readonly SemaphoreSlim _activationLock = new(1, 1);
    private readonly AccountSession _session;

    /// <inheritdoc/>
    public SQLiteAsyncConnection Connection => _session.LocalAccount?.Connection
        ?? throw new InvalidOperationException(
            "No account database is active. Sign in before accessing local data.");

    /// <inheritdoc/>
    public Guid? ActiveUserId => _session.Active?.UserId;

    /// <inheritdoc/>
    public AccountPhotoCache PhotoCache => _session.LocalAccount?.PhotoCache
        ?? throw new InvalidOperationException("No account photo cache is active.");

    /// <inheritdoc/>
    public string ActiveAccountDirectory => _session.LocalAccount?.Directory
        ?? throw new InvalidOperationException(
            "No account storage is active. Sign in before accessing local files.");

    /// <summary>
    /// Initializes a new instance of <see cref="LocalDatabase"/>.
    /// The database filename comes from <see cref="DatabaseSettings"/>;
    /// the account directory is selected during activation.
    /// </summary>
    public LocalDatabase(DatabaseSettings settings, AccountSession? session = null)
    {
        _settings = settings;
        _session = session ?? new();
    }

    /// <inheritdoc/>
    public async Task ActivateAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException(
                "A valid user identifier is required.",
                nameof(userId));

        await _activationLock.WaitAsync(ct);
        try
        {
            if (ActiveUserId == userId)
                return;

            await CloseConnectionAsync();

            var accountDirectory = Path.Combine(
                _settings.RootDirectory ?? throw new InvalidOperationException(
                    "The host must configure the local storage root directory."),
                "accounts",
                userId.ToString("N"));
            Directory.CreateDirectory(accountDirectory);

            var fileName = Path.GetFileName(_settings.FileName);
            if (string.IsNullOrWhiteSpace(fileName))
                throw new InvalidOperationException(
                    "A valid local database file name is required.");

            var connection = new SQLiteAsyncConnection(
                Path.Combine(accountDirectory, fileName),
                SQLiteOpenFlags.ReadWrite |
                SQLiteOpenFlags.Create |
                SQLiteOpenFlags.SharedCache);

            try
            {
                await connection.CreateTableAsync<FishingTripLocalEntity>();
                await connection.CreateTableAsync<SyncMetadataEntity>();
                await connection.CreateTableAsync<CatchLocalEntity>();
                await connection.CreateTableAsync<CustomSpeciesLocalEntity>();
                await connection.CreateTableAsync<SpeciesPreference>();
                await connection.CreateTableAsync<TallyLocalEntity>();
                await connection.RunInTransactionAsync(db =>
                {
                    db.Execute("UPDATE FishingTripLocalEntity SET IsActive = 0 WHERE EndTime IS NOT NULL AND IsActive IS NULL");
                    db.Execute("CREATE UNIQUE INDEX IF NOT EXISTS UX_Active ON FishingTripLocalEntity(IsActive) WHERE IsActive = 1 AND IsDeleted = 0");
                    AssignPendingKeys(db, nameof(FishingTripLocalEntity));
                    AssignPendingKeys(db, nameof(CatchLocalEntity));
                });
            }
            catch
            {
                await connection.CloseAsync();
                throw;
            }

            _session.Active = new(userId, connection, accountDirectory, fileName);
        }
        finally
        {
            _activationLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task CloseAsync(CancellationToken ct = default)
    {
        await _activationLock.WaitAsync(ct);
        try
        {
            await CloseConnectionAsync();
        }
        finally
        {
            _activationLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task WriteAsync(Action<SQLiteConnection> edit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var account = _session.LocalAccount ?? throw new InvalidOperationException("No active database.");
        await account.Connection.RunInTransactionAsync(db =>
        {
            ct.ThrowIfCancellationRequested();
            if (!_session.IsCurrent(account))
                throw new OperationCanceledException("The account closed before the edit.");
            edit(db);
        });
        // Once committed, even a late cancellation must leave the scheduler informed.
        _session.NotifyEdit(account);
    }

    /// <inheritdoc/>
    public async Task ApplyTripSyncAsync(Action<SQLiteConnection> apply, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var owner = _session.Active ?? throw new InvalidOperationException("No active database.");
        await owner.Connection.RunInTransactionAsync(apply);
        // A later catch/photo request may stall or fail. Never defer this to the end of sync.
        await _session.NotifyTripsCommittedAsync(owner);
    }

    private static void AssignPendingKeys(SQLiteConnection db, string table)
    {
        // A pre-upgrade dirty row may already have been submitted before its last edit.
        db.Execute($"UPDATE {table} SET LocalRevision = 2 WHERE LocalRevision IS NULL AND IsDirty = 1");
        var ids = db.QueryScalars<int>(
            $"SELECT Id FROM {table} WHERE ServerId IS NULL AND ClientCreateId IS NULL AND IsDirty = 1");
        foreach (var id in ids)
            db.Execute($"UPDATE {table} SET ClientCreateId = ? WHERE Id = ?", Guid.NewGuid(), id);
    }

    private async Task CloseConnectionAsync()
    {
        var account = _session.Active;
        if (account is null)
            return;

        account.Taps.Close();
        account.PhotoCache.Close();
        _session.Active = null;
        WeakReferenceMessenger.Default.Send(new AccountClosed(account.Connection));
        await account.Connection.CloseAsync();
    }
}
