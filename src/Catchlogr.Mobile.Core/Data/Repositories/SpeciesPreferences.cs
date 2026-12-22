using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Preference writes never schedule an upload or touch catch state.</summary>
public sealed class SpeciesPreferences(ILocalDatabase database) : ISpeciesPreferences
{
    private SQLiteAsyncConnection Active(object scope)
    {
        var connection = database.Connection;
        if (!ReferenceEquals(connection, scope))
            throw new InvalidOperationException("The picker account has changed.");
        return connection;
    }

    /// <inheritdoc/>
    public Task<List<SpeciesPreference>> ReadAsync(object scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Active(scope).Table<SpeciesPreference>().ToListAsync();
    }

    /// <inheritdoc/>
    public async Task<SpeciesPreference> UpdateAsync(object scope, string key, bool? favourite, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entry = new SpeciesPreference { Key = key };
        await Active(scope).RunInTransactionAsync(db =>
        {
            ct.ThrowIfCancellationRequested();
            Active(scope);
            entry = db.Find<SpeciesPreference>(key) ?? entry;
            if (favourite.HasValue)
                entry.Favourite = favourite.Value;
            else
                entry.LastUse = db.ExecuteScalar<long>("SELECT COALESCE(MAX(LastUse), 0) + 1 FROM SpeciesPreference");
            db.InsertOrReplace(entry);
        });
        return entry;
    }
}
