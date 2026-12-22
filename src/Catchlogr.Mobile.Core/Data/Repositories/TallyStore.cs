using System.Text.Json;
using Catchlogr.Sync.Services;
using Catchlogr.Application.Validators;
using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Change only membership rows. Detailed fish and photos have independent lifetimes.</summary>
public sealed class TallyStore(ILocalDatabase database) : ITallyStore
{
    /// <inheritdoc/>
    public Task<List<TallyLocalEntity>> ListAsync(int trip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return database.Connection.Table<TallyLocalEntity>().Where(t => t.TripId == trip && !t.IsDeleted).ToListAsync();
    }

    /// <inheritdoc/>
    public Task<List<TallyLocalEntity>> PendingAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return database.Connection.Table<TallyLocalEntity>().Where(t => t.IsDirty).ToListAsync();
    }

    /// <inheritdoc/>
    public Task SetAsync(object scope, TallyKey key, bool present, CancellationToken ct) =>
        database.WriteAsync(db =>
        {
            var row = Editable(db, scope, key);
            if (row is null && present)
                row = new() { TripId = key.TripId, SpeciesId = key.SpeciesId, CustomSpeciesId = key.CustomSpeciesId,
                    ClientCreateId = Guid.NewGuid(), IsDeleted = true };
            if (row is null || row.IsDeleted != present) return;
            if (!present && !QuickFish.CanRemove(QuickFish.Count(row.TapHistory)))
                throw new TripValidationException("Undo quick fish before removing the tally.");
            SaveEdit(db, row, present);
        }, ct);

    private TallyLocalEntity? Editable(SQLiteConnection db, object scope, TallyKey key)
    {
        if (scope != database.Connection || db.Find<FishingTripLocalEntity>(key.TripId) is not { IsActive: true, IsDeleted: false })
            throw new TripValidationException("Reopen the active trip.");
        RequireSpecies(db, key);
        return Find(db, key);
    }

    /// <inheritdoc/>
    public Task TapAsync(object scope, TallyKey key, PendingTap command, CancellationToken ct) =>
        database.WriteAsync(db =>
        {
            if (Editable(db, scope, key) is not { IsDeleted: false } row)
                throw new TripValidationException("Reopen the tally.");
            var (operation, caughtAt, batch) = command;
            var taps = QuickTap.Read(row.TapHistory);
            var skipped = ReadEmptyUndos(row);
            if (skipped.Contains(operation) || taps.Any(t => t.Id == operation)) return;
            if (QuickFish.Resolve(taps, operation, caughtAt, batch) is not { } tap)
            {
                skipped.Add(operation);
                row.EmptyUndoIds = JsonSerializer.Serialize(skipped);
                db.Update(row);
                return;
            }
            row.TapHistory = QuickTap.Write([.. taps, tap]);
            SaveEdit(db, row, true);
        }, ct);

    /// <inheritdoc/>
    public Task AttachAsync(object scope, TallyKey key, CatchLocalEntity fish, CancellationToken ct) =>
        CatchLocalRepository.WriteAsync(database, db =>
        {
            if (Editable(db, scope, key) is not { IsDeleted: false } row || fish.ClientCreateId is not Guid id)
                throw new TripValidationException("Reopen the tally.");
            var taps = QuickTap.Read(row.TapHistory);
            var marker = new QuickTap(id, null) { DetailOf = fish.DetailOf };
            if (taps.Contains(marker)) return;
            if (db.Find<CatchLocalEntity>(c => c.ClientCreateId == fish.ClientCreateId) is not null)
                throw new TripValidationException("This fish was already saved.");
            ValidateDetail(key, fish, taps);
            CatchLocalRepository.Insert(db, fish);
            row.TapHistory = QuickTap.Write([.. taps, marker]);
            QueueDetail(row, fish);
            SaveEdit(db, row, true);
            ct.ThrowIfCancellationRequested();
        }, ct);

    private static void QueueDetail(TallyLocalEntity row, CatchLocalEntity fish) =>
        row.PendingDetails = JsonSerializer.Serialize<CountedDetail[]>([.. row.Drafts(), new(fish.ToCreateRequest())]);

    private static void ValidateDetail(TallyKey key, CatchLocalEntity fish, QuickTap[] taps)
    {
        if (key != new TallyKey(fish.FishingTripLocalId, fish.SpeciesId, fish.CustomSpeciesId))
            throw new TripValidationException("Choose the tally species.");
        var source = QuickFish.Remaining(taps).SingleOrDefault(t => t.Id == fish.DetailOf);
        if (source.Id == Guid.Empty || taps.Any(t => t.Id == fish.ClientCreateId))
            throw new TripValidationException("This fish is no longer available.");
        if (CreateCatchRequestValidator.DetailError(fish.ToCreateRequest(), source) is string error)
            throw new TripValidationException(error);
    }

    // A later trip correction may exclude an earlier draft time. Advance the tally revision
    // with the edit so an in-flight reply cannot acknowledge the corrected draft.
    internal static void ReviseDraft(SQLiteConnection db, CatchLocalEntity fish)
    {
        if (fish.DetailOf is null || fish.ServerId is not null) return;
        var rows = db.Table<TallyLocalEntity>().Where(t => t.TripId == fish.FishingTripLocalId && t.PendingDetails != null);
        foreach (var row in rows.ToList())
        {
            var drafts = row.Drafts();
            var index = Array.FindIndex(drafts, d => d.Fish.ClientCreateId == fish.ClientCreateId);
            if (index < 0) continue;
            var draft = drafts[index];
            var request = draft.Fish with { CaughtAt = fish.CaughtAt, Timing = CatchTiming.Read(fish.TimingJson) };
            drafts[index] = new(request, fish.IsDeleted);
            if (draft == drafts[index]) return;
            row.PendingDetails = JsonSerializer.Serialize(drafts);
            SaveEdit(db, row, !row.IsDeleted);
            return;
        }
    }

    private static HashSet<Guid> ReadEmptyUndos(TallyLocalEntity row) =>
        row.EmptyUndoIds is null ? [] : JsonSerializer.Deserialize<HashSet<Guid>>(row.EmptyUndoIds) ?? throw new InvalidDataException();

    private static void SaveEdit(SQLiteConnection db, TallyLocalEntity row, bool present)
    {
        row.IsDeleted = !present;
        row.LocalRevision = checked((row.LocalRevision ?? 0) + 1);
        row.LastModifiedUtc = DateTime.UtcNow;
        row.IsDirty = true;
        Persist(db, row);
    }

    private static void RequireSpecies(SQLiteConnection db, TallyKey key)
    {
        var valid = key switch
        {
            (_, null, Guid id) => db.Find<CustomSpeciesLocalEntity>(id) is not null,
            (_, string species, null) => FishCatalogue.Find(species) is not null,
            _ => false
        };
        if (!valid) throw new TripValidationException("Select a catalogue or private species.");
    }

    private static TallyLocalEntity? Find(SQLiteConnection db, TallyKey key) =>
        db.FindWithQuery<TallyLocalEntity>(
            "SELECT * FROM TallyLocalEntity WHERE TripId = ? AND SpeciesId IS ? AND CustomSpeciesId IS ?",
            key.TripId, key.SpeciesId, key.CustomSpeciesId);

    /// <inheritdoc/>
    public async Task MergeAsync(IEnumerable<TallyDto> rows, CancellationToken ct)
    {
        var missing = false;
        await database.Connection.RunInTransactionAsync(db =>
        {
            foreach (var remote in rows)
            {
                ct.ThrowIfCancellationRequested();
                var parent = remote.TripId.ToString();
                var trip = db.Find<FishingTripLocalEntity>(p => p.ServerId == parent);
                if (trip is null) missing = true;
                else if (!trip.IsDeleted) Apply(db, trip.Id, remote);
            }
            if (missing)
                db.Execute("DELETE FROM SyncMetadataEntity WHERE EntityType = ?", Sync.SyncEntityType.FishingTrip);
        });
        if (missing) throw new InvalidDataException("Missing tally parent.");
    }

    private static void Apply(SQLiteConnection db, int trip, TallyDto remote)
    {
        var key = new TallyKey(trip, remote.SpeciesId, remote.CustomSpeciesId);
        RequireSpecies(db, key);
        var row = Find(db, key);
        if (row is null)
        {
            row = new() { TripId = trip, SpeciesId = remote.SpeciesId, CustomSpeciesId = remote.CustomSpeciesId,
                ClientCreateId = remote.Id };
        }
        else if (row.ClientCreateId != remote.Id)
        {
            AdoptIdentity(db, row, remote);
            return;
        }
        else if (row.LocalRevision > remote.Revision)
        {
            AcknowledgePrefix(db, row, remote);
            return;
        }
        else if (row.IsDirty && !row.Matches(remote))
            return;

        Accept(db, row, remote);
    }

    // Apply has matched the account, parent, species and tally GUID. Only retire drafts
    // whose markers occur in an unchanged prefix, leaving the full local history intact.
    private static void AcknowledgePrefix(SQLiteConnection db, TallyLocalEntity row, TallyDto remote)
    {
        if (!row.IsDirty || row.PendingDetails is null) return;
        if (remote.Revision <= row.ConfirmedRevision.GetValueOrDefault()) return;
        var prefix = remote.Taps ?? [];
        if (!MatchesPrefix(row, prefix)) return;

        QuickFish.Validate(remote, null);
        // On upgrade a known count without a revision establishes a baseline only.
        // An unknown count, even for an empty initial membership, is new progress.
        var baseline = row.ConfirmedRevision is null && row.ConfirmedTapCount == prefix.Length;
        Confirm(row, remote);
        if (baseline)
        {
            db.Update(row);
            return;
        }
        RetireDrafts(db, row, prefix);
        SaveEdit(db, row, !row.IsDeleted);
    }

    private static bool MatchesPrefix(TallyLocalEntity row, QuickTap[] prefix) =>
        prefix.Length >= row.ConfirmedTapCount.GetValueOrDefault() &&
        QuickTap.Read(row.TapHistory).AsSpan().StartsWith(prefix);

    private static void Confirm(TallyLocalEntity row, TallyDto remote)
    {
        row.ServerId = remote.Id.ToString();
        row.ConfirmedTapCount = remote.Taps?.Length ?? 0;
        row.ConfirmedRevision = remote.Revision;
    }

    private static void RetireDrafts(SQLiteConnection db, TallyLocalEntity row, QuickTap[] prefix)
    {
        var keys = prefix.Where(t => t.DetailOf.HasValue).Select(t => t.Id).ToHashSet();
        var drafts = row.Drafts();
        var remaining = drafts.Where(d => !keys.Contains(d.Fish.ClientCreateId!.Value)).ToArray();
        if (remaining.Length == drafts.Length) return;

        ReleaseDeletions(db, drafts.Except(remaining));
        row.PendingDetails = remaining.Length == 0 ? null : JsonSerializer.Serialize(remaining);
    }

    // A previous download may have delivered the trip without its memberships.
    private static void AdoptIdentity(SQLiteConnection db, TallyLocalEntity row, TallyDto remote)
    {
        if (row.ServerId is not null) throw new InvalidDataException("Tally identity changed.");
        row.ClientCreateId = remote.Id;
        if (row.IsDeleted == remote.Removed && row.TapHistory is null)
            Accept(db, row, remote);
        else
        {
            QuickTap[] combined = [.. remote.Taps ?? [], .. QuickTap.Read(row.TapHistory)];
            row.TapHistory = QuickTap.Write(combined);
            Confirm(row, remote);
            if (!QuickFish.CanRemove(QuickFish.Count(row.TapHistory))) row.IsDeleted = false;
            row.LocalRevision = checked(Math.Max(row.LocalRevision!.Value, remote.Revision) + 1);
            db.Update(row);
        }
    }

    private static void Accept(SQLiteConnection db, TallyLocalEntity row, TallyDto remote)
    {
        QuickFish.Validate(remote, row.TapHistory);
        row.TapHistory = QuickTap.Write(remote.Taps);
        Confirm(row, remote);
        row.IsDeleted = remote.Removed;
        row.LocalRevision = remote.Revision;
        ReleaseDeletions(db, row.Drafts());
        row.PendingDetails = null;
        row.IsDirty = false;
        Persist(db, row);
    }

    // Once the consumption is durable, normal deletion can look up an earlier lost reply.
    private static void ReleaseDeletions(SQLiteConnection db, IEnumerable<CountedDetail> confirmed)
    {
        foreach (var draft in confirmed.Where(d => d.Deleted))
            db.Execute("UPDATE CatchLocalEntity SET DetailOf = NULL WHERE ClientCreateId = ? AND IsDeleted = 1",
                draft.Fish.ClientCreateId);
    }

    private static void Persist(SQLiteConnection db, TallyLocalEntity row)
    {
        if (row.Id == 0) db.Insert(row);
        else db.Update(row);
    }
}
