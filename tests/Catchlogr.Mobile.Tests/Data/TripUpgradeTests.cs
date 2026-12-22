using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Sync.Entities;
using FluentAssertions;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Reopens a physical pre-lifecycle database between user decisions.</summary>
public sealed class TripUpgradeTests
{
    /// <summary>Resolve ambiguous rows without inferring an end or changing child data.</summary>
    [Fact]
    public async Task InterruptedReview_RetainsChoicesAndPendingPhoto()
    {
        var root = Directory.CreateTempSubdirectory();
        var db = new LocalDatabase(new() { RootDirectory = root.FullName, FileName = "legacy.db3" });
        var user = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        var start = DateTime.UtcNow.AddDays(-1);
        var trips = new FishingTripLocalRepository(db);
        async Task Restart()
        {
            await db.CloseAsync(ct);
            await db.ActivateAsync(user, ct);
        }
        try
        {
            await db.ActivateAsync(user, ct);
            await db.Connection.ExecuteAsync("ALTER TABLE FishingTripLocalEntity DROP COLUMN PlannedEndTime");
            await db.Connection.ExecuteAsync("DROP INDEX UX_Active");
            await db.Connection.ExecuteAsync("ALTER TABLE FishingTripLocalEntity DROP COLUMN IsActive");
            await db.Connection.ExecuteAsync("""
                INSERT INTO FishingTripLocalEntity (Id,Name,IsDirty,IsDeleted,StartTime,EndTime)
                VALUES (1,'A',1,0,?,NULL),(2,'B',1,0,?,NULL),(3,'Known',1,0,?,?)
                """, start, start, start, start.AddHours(1));
            await db.Connection.InsertAsync(new CatchLocalEntity
            {
                FishingTripLocalId = 1, Species = "Pike", CaughtAt = start.AddMinutes(5),
                LocalPhotoPath = "pike.jpg", IsPhotoUploadPending = true
            });
            await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN TimingJson");
            await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN DetailOf");
            await db.Connection.ExecuteAsync("ALTER TABLE TallyLocalEntity DROP COLUMN PendingDetails");
            await db.Connection.ExecuteAsync("DROP TABLE CustomSpeciesLocalEntity");
            await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN CustomSpeciesId");
            await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN SpeciesId");
            await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN OriginalSpecies");
            await Restart();
            (await trips.GetAllAsync(ct)).Should().ContainSingle(t => t.IsActive == false && t.Name == "Known");
            await Assert.ThrowsAsync<TripValidationException>(() => trips.AddAsync(new(), ct));
            var first = (await trips.GetByIdAsync(1, ct))!;
            first.PlannedEndTime.Should().BeNull();
            first.IsActive.Should().BeNull();
            first.IsActive = false;
            first.EndTime = start.AddMinutes(2);
            await Assert.ThrowsAsync<TripValidationException>(() => trips.UpdateAsync(first, ct));
            first.EndTime = null;
            await trips.UpdateAsync(first, ct);
            await Restart();
            var second = (await trips.GetByIdAsync(2, ct))!;
            second.IsActive.Should().BeNull();
            second.IsActive = true;
            await trips.UpdateAsync(second, ct);
            await Restart();
            var rows = await trips.GetAllAsync(ct);
            rows.Should().HaveCount(3).And.ContainSingle(t => t.IsActive == true && t.Id == 2);
            rows.Should().ContainSingle(t => t.Id == 1 && t.EndTime == null && t.IsActive == false && t.CatchCount == 1);
            var fish = (await new CatchLocalRepository(db).GetByTripIdAsync(1, ct)).Should().ContainSingle().Which;
            fish.Species.Should().Be("Pike");
            fish.SpeciesId.Should().BeNull();
            fish.CustomSpeciesId.Should().BeNull();
            fish.OriginalSpecies.Should().BeNull();
            fish.CaughtAt.Should().Be(start.AddMinutes(5));
            fish.IsDirty.Should().BeTrue();
            fish.IsPhotoUploadPending.Should().BeTrue();
            fish.LocalPhotoPath.Should().Be("pike.jpg");
        }
        finally
        {
            await db.CloseAsync(ct);
            root.Delete(true);
        }
    }
}
