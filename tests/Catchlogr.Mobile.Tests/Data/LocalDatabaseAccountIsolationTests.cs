using Catchlogr.Mobile.Core.Configuration;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Sync;
using Catchlogr.Sync.Entities;
using FluentAssertions;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>
/// Tests physical SQLite isolation between accounts using the same app installation.
/// </summary>
public sealed class LocalDatabaseAccountIsolationTests
{
    /// <summary>Verifies that local data and sync cursors remain private to each account.</summary>
    [Fact]
    public async Task ActivateAsync_DifferentAccounts_UsesIsolatedDataAndSyncMetadata()
    {
        var rootDirectory = CreateTemporaryRoot();
        var database = CreateDatabase(rootDirectory);
        var tripRepository = new FishingTripLocalRepository(database);
        var metadataRepository = new SyncMetadataRepository(database);
        var firstUserId = Guid.NewGuid();
        var secondUserId = Guid.NewGuid();
        var firstSyncUtc = new DateTime(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            await database.ActivateAsync(
                firstUserId,
                TestContext.Current.CancellationToken);
            await tripRepository.AddAsync(
                new FishingTripLocalEntity { Name = "First user's trip" },
                TestContext.Current.CancellationToken);
            await metadataRepository.SetLastSyncAsync(
                SyncEntityType.FishingTrip,
                firstSyncUtc,
                TestContext.Current.CancellationToken);

            await database.ActivateAsync(
                secondUserId,
                TestContext.Current.CancellationToken);

            (await tripRepository.GetAllAsync(
                TestContext.Current.CancellationToken)).Should().BeEmpty();
            (await metadataRepository.GetLastSyncAsync(
                SyncEntityType.FishingTrip,
                TestContext.Current.CancellationToken)).Should().BeNull();

            await tripRepository.AddAsync(
                new FishingTripLocalEntity { Name = "Second user's trip" },
                TestContext.Current.CancellationToken);

            await database.ActivateAsync(
                firstUserId,
                TestContext.Current.CancellationToken);

            var firstUserTrips = await tripRepository.GetAllAsync(
                TestContext.Current.CancellationToken);
            firstUserTrips.Should().ContainSingle()
                .Which.Name.Should().Be("First user's trip");
            (await metadataRepository.GetLastSyncAsync(
                SyncEntityType.FishingTrip,
                TestContext.Current.CancellationToken)).Should().Be(firstSyncUtc);

            Directory.Exists(Path.Combine(
                rootDirectory,
                "accounts",
                firstUserId.ToString("N"))).Should().BeTrue();
            Directory.Exists(Path.Combine(
                rootDirectory,
                "accounts",
                secondUserId.ToString("N"))).Should().BeTrue();
        }
        finally
        {
            await database.CloseAsync(
                TestContext.Current.CancellationToken);
            DeleteTemporaryRoot(rootDirectory);
        }
    }

    /// <summary>Verifies that repositories cannot access storage while signed out.</summary>
    [Fact]
    public void Connection_NoActiveAccount_ThrowsInvalidOperationException()
    {
        var rootDirectory = CreateTemporaryRoot();
        var database = CreateDatabase(rootDirectory);

        try
        {
            var action = () => _ = database.Connection;

            action.Should().Throw<InvalidOperationException>();
            database.ActiveUserId.Should().BeNull();
        }
        finally
        {
            DeleteTemporaryRoot(rootDirectory);
        }
    }

    /// <summary>Upgrading pre-key tables assigns pending creates once and keeps linked data intact.</summary>
    [Fact]
    public async Task ActivateAsync_LegacyCreates_KeepKeysAcrossRestart()
    {
        var root = CreateTemporaryRoot();
        var user = Guid.NewGuid();
        var linked = Guid.NewGuid().ToString();
        var database = CreateDatabase(root);
        var ct = TestContext.Current.CancellationToken;
        var cursor = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            await database.ActivateAsync(user, ct);
            var connection = database.Connection;
            await connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN IsPhotoRemovalPending");
            foreach (var table in new[] { "FishingTripLocalEntity", "CatchLocalEntity" })
            {
                await connection.ExecuteAsync($"DROP INDEX {table}_ClientCreateId");
                await connection.ExecuteAsync($"ALTER TABLE {table} DROP COLUMN ClientCreateId");
                await connection.ExecuteAsync($"ALTER TABLE {table} DROP COLUMN LocalRevision");
            }
            await connection.ExecuteAsync("INSERT INTO FishingTripLocalEntity (Id,Name,IsDirty,IsDeleted) VALUES (7,'Lake',1,0)");
            await connection.ExecuteAsync("INSERT INTO FishingTripLocalEntity (Id,ServerId,IsDirty,IsDeleted) VALUES (8,?,0,0)", linked);
            await connection.ExecuteAsync("""
                INSERT INTO CatchLocalEntity (FishingTripLocalId,Species,IsDirty,IsDeleted,LocalPhotoPath,IsPhotoUploadPending)
                VALUES (7,'Pike',1,0,'fish.jpg',1),(7,'Pike',1,0,NULL,0)
                """);
            var linkedFish = Guid.NewGuid().ToString();
            await connection.ExecuteAsync("""
                INSERT INTO CatchLocalEntity (FishingTripLocalId,FishingTripServerId,ServerId,Species,IsDirty,IsDeleted)
                VALUES (8,?,?,'Perch',0,0)
                """, linked, linkedFish);
            var metadata = new SyncMetadataRepository(database);
            await metadata.SetLastSyncAsync(SyncEntityType.Catch, cursor, ct);
            await database.CloseAsync(ct);
            await database.ActivateAsync(user, ct);
            var trips = new FishingTripLocalRepository(database);
            var catches = new CatchLocalRepository(database);
            var tripKey = (await trips.GetByIdAsync(7, ct))!.ClientCreateId;
            tripKey.Should().NotBeNull();
            var keys = (await catches.GetByTripIdAsync(7, ct)).Select(c => c.ClientCreateId).ToArray();
            keys.Should().HaveCount(2).And.NotContainNulls().And.OnlyHaveUniqueItems();

            await database.CloseAsync(ct);
            await database.ActivateAsync(user, ct);
            (await trips.GetByIdAsync(7, ct))!.ClientCreateId.Should().Be(tripKey);
            var original = await trips.GetByIdAsync(8, ct);
            original!.ServerId.Should().Be(linked);
            original.ClientCreateId.Should().BeNull();
            var existing = (await catches.GetByTripIdAsync(8, ct)).Should().ContainSingle().Subject;
            existing.FishingTripServerId.Should().Be(linked);
            existing.ServerId.Should().Be(linkedFish);
            existing.ClientCreateId.Should().BeNull();
            var fish = await catches.GetByTripIdAsync(7, ct);
            fish.Select(c => c.ClientCreateId).Should().BeEquivalentTo(keys);
            fish.Should().ContainSingle(c => c.IsDirty && c.IsPhotoUploadPending && c.LocalPhotoPath == "fish.jpg");
            (await metadata.GetLastSyncAsync(SyncEntityType.Catch, ct)).Should().Be(cursor);
        }
        finally
        {
            await database.CloseAsync(ct);
            DeleteTemporaryRoot(root);
        }
    }

    private static LocalDatabase CreateDatabase(string rootDirectory)
    {
        return new LocalDatabase(new DatabaseSettings
        {
            RootDirectory = rootDirectory,
            FileName = "catchlogr.db3"
        });
    }

    private static string CreateTemporaryRoot()
    {
        var rootDirectory = Path.Combine(
            Path.GetTempPath(),
            "Catchlogr.Mobile.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDirectory);
        return rootDirectory;
    }

    private static void DeleteTemporaryRoot(string rootDirectory)
    {
        if (Directory.Exists(rootDirectory))
            Directory.Delete(rootDirectory, recursive: true);
    }
}
