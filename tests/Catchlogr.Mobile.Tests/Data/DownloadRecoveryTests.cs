using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Sync;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Services;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SQLite;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Exercises the strict server boundary against a reopened account database.</summary>
public sealed class DownloadRecoveryTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly Guid _user = Guid.NewGuid();
    private readonly DateTime _time = new(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly List<FishingTripResponse> _trips = [];
    private readonly List<CatchResponse> _fish = [];
    private readonly IPhotoApiClient _photos = Substitute.For<IPhotoApiClient>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _parents;
    private readonly CatchLocalRepository _children;
    private readonly SyncMetadataRepository _metadata;
    private readonly SyncOrchestrator _sync;

    /// <summary>Use server time and only return rows newer than the requested boundary.</summary>
    public DownloadRecoveryTests()
    {
        _db = new(new() { RootDirectory = _root });
        _parents = new(_db);
        _children = new(_db);
        _metadata = new(_db);
        var trips = Substitute.For<IFishingTripApiClient>();
        var catches = Substitute.For<ICatchApiClient>();
        trips.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => _trips.Where(t => t.LastModified > call.Arg<DateTime>()).ToList());
        catches.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => _fish.Where(c => c.LastModifiedAt > call.Arg<DateTime>()).ToList());
        _sync = new(new FishingTripSyncService(_parents, _metadata, trips, NullLogger<FishingTripSyncService>.Instance),
            new CatchSyncService(_children, _parents, _metadata, catches, _photos, NullLogger<CatchSyncService>.Instance),
            NullLogger<SyncOrchestrator>.Instance);
    }

    private Guid Seed(DateTime time)
    {
        var id = Guid.NewGuid();
        _trips.Add(new(id, "Lake", null, null, null, null, null, time, time, null, time, time,
            null, null, null, null, null, null, null, null));
        _fish.Add(new(Guid.NewGuid(), id, "Pike", null, null, null, null, time, time, null, null, null, null));
        return id;
    }

    private async Task ReopenAsync()
    {
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
    }

    /// <summary>A failure at the cursor write rolls back all rows in that stream only.</summary>
    [Theory]
    [InlineData(SyncEntityType.FishingTrip)]
    [InlineData(SyncEntityType.Catch)]
    public async Task InterruptedCommit_ReplaysWholeStream(string stream)
    {
        await ReopenAsync();
        Seed(_time);
        Seed(_time);
        await _db.Connection.ExecuteAsync($"""
            CREATE TEMP TRIGGER fail BEFORE INSERT ON SyncMetadataEntity
            WHEN NEW.EntityType = '{stream}' BEGIN SELECT RAISE(ABORT, 'interrupted'); END
            """);
        await Assert.ThrowsAsync<SQLiteException>(() => _sync.SyncAsync(_ct));
        await ReopenAsync();
        (await _metadata.GetLastSyncAsync(stream, _ct)).Should().BeNull();
        (await _parents.GetAllAsync(_ct)).Should().HaveCount(stream == SyncEntityType.Catch ? 2 : 0);
        (await _children.GetAllAsync(_ct)).Should().BeEmpty();
        await _sync.SyncAsync(_ct);
        await ReopenAsync();
        (await _metadata.GetLastSyncAsync(stream, _ct)).Should().Be(_time);
        Seed(_time);
        await _sync.SyncAsync(_ct);
        await _sync.SyncAsync(_ct);
        await AssertReachableAsync();
    }

    private async Task AssertReachableAsync()
    {
        var trips = await _parents.GetAllAsync(_ct);
        trips.Select(t => t.ServerId).Should().BeEquivalentTo(_trips.Select(t => t.Id.ToString()));
        foreach (var trip in trips)
        {
            var catches = await _children.GetByTripIdAsync(trip.Id, _ct);
            catches.Select(c => c.ServerId).Should().BeEquivalentTo(
                _fish.Where(c => c.FishingTripId.ToString() == trip.ServerId).Select(c => c.Id.ToString()));
        }
    }

    /// <summary>A missing parent older than the trip cursor is recovered on retry.</summary>
    [Fact]
    public async Task MissingOlderParent_DoesNotLoseCatch()
    {
        await ReopenAsync();
        Seed(_time.AddDays(-1));
        var absent = _trips.Single();
        _trips.Clear();
        Seed(_time);
        await _sync.SyncAsync(_ct);
        await ReopenAsync();
        (await _metadata.GetLastSyncAsync(SyncEntityType.Catch, _ct)).Should().BeNull();
        _trips.Add(absent);
        await _sync.SyncAsync(_ct);
        await _sync.SyncAsync(_ct);
        await AssertReachableAsync();
        (await _metadata.GetLastSyncAsync(SyncEntityType.Catch, _ct)).Should().Be(_time);
    }

    /// <summary>Cancel inside SQLite, after the first write, with an earlier durable cursor.</summary>
    [Theory]
    [InlineData(nameof(FishingTripLocalEntity), SyncEntityType.FishingTrip)]
    [InlineData(nameof(CatchLocalEntity), SyncEntityType.Catch)]
    public async Task CancellationDuringWrite_RollsBackToPreviousCursor(string table, string stream)
    {
        await ReopenAsync();
        Seed(_time);
        await _sync.SyncAsync(_ct);
        Seed(_time.AddDays(1));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        _db.Connection.GetConnection().TableChanged += (_, change) =>
        {
            if (change.Table.TableName == table && change.Action == NotifyTableChangedAction.Insert)
                cancel.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sync.SyncAsync(cancel.Token));
        await ReopenAsync();
        (await _metadata.GetLastSyncAsync(stream, _ct)).Should().Be(_time);
        (await _children.GetAllAsync(_ct)).Should().ContainSingle();
        (await _parents.GetAllAsync(_ct)).Should().HaveCount(stream == SyncEntityType.Catch ? 2 : 1);
        await _sync.SyncAsync(_ct);
        await AssertReachableAsync();
    }

    /// <summary>A local edit after preparation wins even as the rest of the batch commits.</summary>
    [Fact]
    public async Task EditDuringPhotoRequest_PreservesDirtyCatch()
    {
        await ReopenAsync();
        Seed(_time);
        await _sync.SyncAsync(_ct);
        _fish[0] = _fish[0] with { PhotoUrl = "photo", LastModifiedAt = _time.AddHours(1) };
        _photos.DownloadAsync("photo", Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            var edit = (await _children.GetAllAsync(_ct)).Single();
            edit.Species = "Perch";
            await _children.UpdateAsync(edit, _ct);
            return "cached";
        });
        await _sync.SyncAsync(_ct);
        await ReopenAsync();
        var saved = (await _children.GetDirtyAsync(_ct)).Single();
        saved.Species.Should().Be("Perch");
        saved.LocalPhotoPath.Should().BeNull();
        (await _metadata.GetLastSyncAsync(SyncEntityType.Catch, _ct)).Should().Be(_time.AddHours(1));
    }

    /// <summary>Overlapping GUIDs and later cursors on another account or backend stay separate.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Download_IsolatedAcrossScopes(bool changeBackend)
    {
        await ReopenAsync();
        Seed(_time);
        await _sync.SyncAsync(_ct);
        var other = changeBackend ? new LocalDatabase(new() { RootDirectory = _root, FileName = "other.db3" }) : _db;
        await other.ActivateAsync(changeBackend ? _user : Guid.NewGuid(), _ct);
        try
        {
            var metadata = new SyncMetadataRepository(other);
            (await metadata.GetLastSyncAsync(SyncEntityType.Catch, _ct)).Should().BeNull();
            (await metadata.GetLastSyncAsync(SyncEntityType.FishingTrip, _ct)).Should().BeNull();
            var trip = new FishingTripLocalEntity { Name = "Other", ServerId = _trips.Single().Id.ToString(), IsDirty = false };
            await metadata.CommitTripsAsync([trip], _time.AddDays(1), _ct);
            var fish = new CatchLocalEntity
            {
                FishingTripLocalId = trip.Id, FishingTripServerId = trip.ServerId,
                ServerId = _fish.Single().Id.ToString(), Species = "Other", IsDirty = false
            };
            await metadata.CommitCatchesAsync([fish], _time.AddDays(1), _ct);
            (await new CatchLocalRepository(other).GetAllAsync(_ct)).Single().Species.Should().Be("Other");
        }
        finally
        {
            await other.CloseAsync(_ct);
        }

        await ReopenAsync();
        (await _children.GetAllAsync(_ct)).Single().Species.Should().Be("Pike");
        (await _parents.GetAllAsync(_ct)).Single().Name.Should().Be("Lake");
        (await _metadata.GetLastSyncAsync(SyncEntityType.Catch, _ct)).Should().Be(_time);
        (await _metadata.GetLastSyncAsync(SyncEntityType.FishingTrip, _ct)).Should().Be(_time);
    }

    /// <summary>Legacy cursors could be ahead of unapplied data in both streams.</summary>
    [Fact]
    public async Task LegacyCursors_ReplayMissingHistoryOnce()
    {
        await ReopenAsync();
        Seed(_time);
        foreach (var legacy in new[] { "FishingTrip", "Catch" })
            await _db.Connection.InsertAsync(new SyncMetadataEntity { EntityType = legacy, LastSyncUtc = _time.AddDays(1) });
        await _parents.AddAsync(new() { Name = "Pending" }, _ct);
        await ReopenAsync();
        await _sync.SyncAsync(_ct);
        await ReopenAsync();
        (await _parents.GetDirtyAsync(_ct)).Single().Name.Should().Be("Pending");
        (await _children.GetAllAsync(_ct)).Single().ServerId.Should().Be(_fish.Single().Id.ToString());
        (await _metadata.GetLastSyncAsync(SyncEntityType.Catch, _ct)).Should().Be(_time);
        (await _metadata.GetLastSyncAsync(SyncEntityType.FishingTrip, _ct)).Should().Be(_time);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync();
        Directory.Delete(_root, true);
    }
}
