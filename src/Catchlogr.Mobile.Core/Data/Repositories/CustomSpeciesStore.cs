using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Private names live only in the activated SQLite database.</summary>
public sealed class CustomSpeciesStore(ILocalDatabase database) : ICustomSpeciesStore
{
    /// <inheritdoc/>
    public object? Scope => database.ActiveUserId is null ? null : database.Connection;

    /// <inheritdoc/>
    public Task<List<CustomSpeciesDto>> ListAsync(CancellationToken ct) => ReadAsync(false, ct);

    /// <inheritdoc/>
    public Task<List<CustomSpeciesDto>> PendingAsync(CancellationToken ct) => ReadAsync(true, ct);

    private async Task<List<CustomSpeciesDto>> ReadAsync(bool pending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var query = database.Connection.Table<CustomSpeciesLocalEntity>();
        if (pending) query = query.Where(row => row.IsDirty);
        var rows = await query.ToListAsync();
        return rows.ConvertAll(row => new CustomSpeciesDto(row.Id, row.Name));
    }

    /// <inheritdoc/>
    public Task AddAsync(CustomSpeciesDto choice, CancellationToken ct)
    {
        if (choice.Id == Guid.Empty || PrivateSpeciesName.Normalize(choice.Name) is not string name)
            throw new ArgumentException("A private species needs an identity and name.", nameof(choice));
        return database.WriteAsync(db => db.Insert(new CustomSpeciesLocalEntity
            { Id = choice.Id, Name = name, IsDirty = true }), ct);
    }

    /// <inheritdoc/>
    public Task MergeAsync(IEnumerable<CustomSpeciesDto> choices, CancellationToken ct) =>
        database.Connection.RunInTransactionAsync(db =>
        {
            foreach (var choice in choices)
            {
                ct.ThrowIfCancellationRequested();
                var row = db.Find<CustomSpeciesLocalEntity>(choice.Id);
                if (row is null)
                    db.Insert(new CustomSpeciesLocalEntity { Id = choice.Id, Name = choice.Name });
                else if (row.IsDirty && row.Name == choice.Name)
                {
                    row.IsDirty = false;
                    db.Update(row);
                }
            }
        });
}
