using SQLite;

namespace Catchlogr.Mobile.Core.Data;

/// <summary>A unique lifetime even when the same account signs back in.</summary>
internal sealed class AccountActivation(Guid userId, SQLiteAsyncConnection connection, string directory, string databaseFileName)
{
    internal TapQueue Taps { get; } = new();
    internal PendingSaves Saves { get; } = new();
    internal Guid UserId { get; } = userId;
    internal SQLiteAsyncConnection Connection { get; } = connection;
    internal string Directory { get; } = directory;
    internal AccountPhotoCache PhotoCache { get; } = new(directory, databaseFileName);
    internal SemaphoreSlim SyncLock { get; } = new(1, 1);
}
