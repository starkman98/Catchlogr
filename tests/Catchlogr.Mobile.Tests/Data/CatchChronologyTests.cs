using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Exercise the form and the real SQLite commit against different parent snapshots.</summary>
public sealed class CatchChronologyTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly CatchLocalRepository _catches;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    /// <summary>Use independent account storage per case.</summary>
    public CatchChronologyTests()
    {
        _db = new(new() { RootDirectory = _root.FullName });
        _trips = new(_db);
        _catches = new(_db);
    }

    /// <summary>Neither a missing parent nor stale form validation may create an orphan.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("deleted")]
    [InlineData("closed")]
    public async Task SaveAfterParentChange_StaysOnForm(string change)
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var start = DateTime.UtcNow.AddDays(-1);
        var id = await _trips.AddAsync(new() { Name = "Lake", StartTime = start }, _ct);
        var stale = await _trips.GetByIdAsync(id, _ct);
        var ui = Substitute.For<IAppInteraction>();
        var nav = Substitute.For<IAppNavigator>();
        var lookup = Substitute.For<IFishingTripLocalRepository>();
        if (change != "missing")
            lookup.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(stale);
        var form = new AddEditCatchViewModel(ui, nav, new(_catches, lookup, Substitute.For<ICustomSpeciesStore>()), Substitute.For<IPhotoCaptureService>());
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = id });
        form.Species = "Pike";
        if (change == "closed")
        {
            var current = (await _trips.GetByIdAsync(id, _ct))!;
            current.IsActive = false;
            current.EndTime = start.AddMinutes(10);
            await _trips.UpdateAsync(current, _ct);
        }
        else if (change == "deleted")
            await _trips.DeleteAsync(id, _ct);
        await form.SaveCommand.ExecuteAsync(null);
        (await _catches.GetAllAsync(_ct)).Should().BeEmpty();
        await ui.Received().DisplayAlertAsync("Validation", Arg.Any<string>(), "OK");
        await nav.DidNotReceive().GoToAsync("..", Arg.Any<CancellationToken>());
    }

    /// <summary>A stale edit cannot move a previously valid catch outside the new interval.</summary>
    [Fact]
    public async Task EditAfterClosure_PreservesExistingCatch()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var start = DateTime.UtcNow.AddDays(-1);
        var trip = new FishingTripLocalEntity { Name = "Lake", StartTime = start };
        await _trips.AddAsync(trip, _ct);
        var id = await _catches.AddAsync(new() { FishingTripLocalId = trip.Id, Species = "Pike", CaughtAt = start }, _ct);
        var edit = (await _catches.GetByIdAsync(id, _ct))!;
        trip.EndTime = start.AddHours(1);
        trip.IsActive = false;
        await _trips.UpdateAsync(trip, _ct);
        edit.CaughtAt = start.AddHours(2);
        await Assert.ThrowsAsync<TripValidationException>(() => _catches.UpdateAsync(edit, _ct));
        (await _catches.GetByIdAsync(id, _ct))!.CaughtAt.Should().Be(start);
    }

    /// <summary>Both SQLite write directions accept a shared microsecond without rewriting exact ticks.</summary>
    [Fact]
    public async Task InclusiveBounds_PreserveSubMicrosecondHistory()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var start = DateTime.UtcNow.Date.AddDays(-1);
        var end = start.AddHours(1);
        var trip = new FishingTripLocalEntity { Name = "Lake", StartTime = start.AddTicks(7), EndTime = end };
        await _trips.AddAsync(trip, _ct);
        async Task<int> Add(DateTime time) => await _catches.AddAsync(new()
            { FishingTripLocalId = trip.Id, Species = "Pike", CaughtAt = time }, _ct);
        var early = await Add(start);
        var late = await Add(end.AddTicks(9));
        await Assert.ThrowsAsync<TripValidationException>(() => Add(start.AddTicks(-1)));
        await Assert.ThrowsAsync<TripValidationException>(() => Add(end.AddTicks(10)));
        trip.Note = "Keep both fish";
        await _trips.UpdateAsync(trip, _ct);
        trip.EndTime = end.AddTicks(-1);
        await Assert.ThrowsAsync<TripValidationException>(() => _trips.UpdateAsync(trip, _ct));
        (await _trips.GetByIdAsync(trip.Id, _ct))!.StartTime.Should().Be(start.AddTicks(7));
        (await _catches.GetByIdAsync(early, _ct))!.CaughtAt.Should().Be(start);
        (await _catches.GetByIdAsync(late, _ct))!.CaughtAt.Should().Be(end.AddTicks(9));
    }

    /// <summary>A planned end cannot release an active slot.</summary>
    [Fact]
    public async Task FutureClosure_LeavesTripActive()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var trip = new FishingTripLocalEntity { Name = "Lake" };
        await _trips.AddAsync(trip, _ct);
        trip.IsActive = false;
        trip.EndTime = DateTime.UtcNow.AddDays(1);
        await Assert.ThrowsAsync<TripValidationException>(() => _trips.UpdateAsync(trip, _ct));
        (await _trips.GetByIdAsync(trip.Id, _ct))!.IsActive.Should().BeTrue();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync();
        _root.Delete(true);
    }
}
