using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Dashboard entry and first saves on isolated SQLite storage.</summary>
public sealed class DashboardTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly TripRefresh _visible;
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly CatchLocalRepository _fish;
    private readonly IAppNavigator _nav = Substitute.For<IAppNavigator>();
    private readonly IAppInteraction _ui = Substitute.For<IAppInteraction>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    /// <summary>Each test owns its account database.</summary>
    public DashboardTests()
    {
        var session = new AccountSession();
        _visible = new(session);
        _db = new(new() { RootDirectory = _root.FullName }, session);
        _trips = new(_db);
        _fish = new(_db);
    }

    private FishingTripDetailsViewModel Details(int trip)
    {
        var choices = new CustomSpeciesStore(_db);
        var panel = new TallyPanel(new TallyStore(_db), choices, new(choices, _ui), _ui, Substitute.For<ILogger<TallyPanel>>());
        return new(_ui, _nav, _trips, _fish, Substitute.For<ISyncOrchestrator>(),
            Substitute.For<IPhotoCaptureService>(), _visible, panel) { TripLocalIdQuery = trip.ToString() };
    }

    private static async Task PrepareAsync(TallyPanel panel, string query, bool create = false)
    {
        await panel.OpenCommand.ExecuteAsync(null);
        panel.Picker.Query = query;
        if (create) await panel.Picker.CreatePrivateCommand.ExecuteAsync(null);
        else await panel.Picker.SelectCommand.ExecuteAsync(panel.Picker.Results.First(r => r.Fish != null));
        await panel.AddCommand.ExecuteAsync(null);
    }

    /// <summary>Neither the rendered warning nor its exception field may disclose private storage details.</summary>
    [Theory]
    [InlineData("save")]
    [InlineData("reload")]
    public async Task Tally_LogsOnlyOperationAndExceptionType(string operation)
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var logger = Substitute.For<ILogger<TallyPanel>>();
        var choices = new CustomSpeciesStore(_db);
        var store = Substitute.For<ITallyStore>();
        var failure = new IOException("/secret/private-species.jpg");
        if (operation == "save")
            store.SetAsync(Arg.Any<object>(), Arg.Any<Sync.Entities.TallyKey>(), true, Arg.Any<CancellationToken>())
                .Returns(Task.FromException(failure));
        var panel = new TallyPanel(store, choices, new(choices, _ui), _ui, logger);
        panel.Display(new() { Id = 1, IsActive = true }, [], _ => Task.FromException(failure));
        await PrepareAsync(panel, "gös");
        var warning = logger.ReceivedCalls().Single().GetArguments();
        warning[0].Should().Be(LogLevel.Warning);
        warning[2]!.ToString().Should().Be($"Tally {operation} failed (IOException).");
        warning[3].Should().BeNull();
    }

    /// <summary>Upgrade without inferring membership, then count exact identities across restart and recreation.</summary>
    [Fact]
    public async Task Tally_UpgradeAndRestartPreserveDetailsAndPhoto()
    {
        var account = Guid.NewGuid();
        await _db.ActivateAsync(account, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        var photo = await SeedDetailsAsync(trip);
        await _db.Connection.ExecuteAsync("DROP TABLE TallyLocalEntity");
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        var details = Details(trip);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        panel.Rows.Should().BeEmpty();
        await PrepareAsync(panel, "gös");
        await PrepareAsync(panel, "Perca lucioperca");
        await PrepareAsync(panel, "gös", true);
        panel.Rows.Select(r => r.Total).Should().BeEquivalentTo([2, 0]);
        details.CatchesCount.Should().Be(4);
        var original = (await new TallyStore(_db).ListAsync(trip, _ct)).Single(t => t.SpeciesId != null);
        await panel.RemoveCommand.ExecuteAsync(panel.Rows.Single(r => r.SpeciesId != null));
        panel.Rows.Should().ContainSingle().Which.Total.Should().Be(0);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        details = Details(trip);
        await details.OnPageAppearingAsync(_ct);
        panel = details.Tallies!;
        panel.Rows.Should().ContainSingle().Which.Label.Should().Contain("Private");
        await PrepareAsync(panel, "gös");
        panel.Rows.Single(r => r.SpeciesId != null).Total.Should().Be(2);
        var restored = (await new TallyStore(_db).ListAsync(trip, _ct)).Single(t => t.SpeciesId != null);
        restored.ClientCreateId.Should().Be(original.ClientCreateId);
        restored.LocalRevision.Should().Be(3);
        (await _fish.GetByIdAsync(photo.Id, _ct)).Should().BeEquivalentTo(photo);
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(4);
    }

    private async Task<Catchlogr.Sync.Entities.CatchLocalEntity> SeedDetailsAsync(int trip)
    {
        const string zander = "urn:lsid:dyntaxa.se:Taxon:206199";
        foreach (var id in new[] { zander, null, "urn:lsid:dyntaxa.se:Taxon:206139" })
            await _fish.AddAsync(new() { FishingTripLocalId = trip, CaughtAt = DateTime.UtcNow,
                Species = "gös", SpeciesId = id }, _ct);
        var deleted = await _fish.AddAsync(new() { FishingTripLocalId = trip, CaughtAt = DateTime.UtcNow,
            Species = "gös", SpeciesId = zander }, _ct);
        await _fish.DeleteAsync(deleted, _ct);
        var photo = await _fish.AddAsync(new() { FishingTripLocalId = trip, CaughtAt = DateTime.UtcNow,
            Species = "gös", SpeciesId = zander, LocalPhotoPath = "pending.jpg", IsPhotoUploadPending = true }, _ct);
        return (await _fish.GetByIdAsync(photo, _ct))!;
    }

    /// <summary>Empty memberships do not create catches or leak through reused local trip IDs.</summary>
    [Fact]
    public async Task Tally_EmptyTripAndAccountSwitch()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        var details = Details(trip);
        await details.OnPageAppearingAsync(_ct);
        await PrepareAsync(details.Tallies!, "gös");
        details.Tallies!.Rows.Should().ContainSingle().Which.Total.Should().Be(0);
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        (await _trips.AddAsync(new() { Name = "Bay" }, _ct)).Should().Be(trip);
        await details.Tallies.RemoveCommand.ExecuteAsync(details.Tallies.Rows.Single());
        (await new TallyStore(_db).PendingAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>A missing parent requests replay of the trip stream without disturbing the catch cursor.</summary>
    [Fact]
    public async Task Tally_OrphanSnapshotReplaysTripsOnly()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var metadata = new SyncMetadataRepository(_db);
        var cursor = DateTime.UtcNow;
        await metadata.CommitTripsAsync([], cursor, _ct);
        await metadata.CommitCatchesAsync([], cursor, _ct);
        var store = new TallyStore(_db);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.MergeAsync(
            [new(Guid.NewGuid(), Guid.NewGuid(), "urn:lsid:dyntaxa.se:Taxon:206139", null, 1, false)], _ct));
        (await metadata.GetLastSyncAsync(Sync.SyncEntityType.FishingTrip, _ct)).Should().BeNull();
        (await metadata.GetLastSyncAsync(Sync.SyncEntityType.Catch, _ct)).Should().Be(cursor);
    }

    private FishingTripsViewModel Dashboard(IConnectivityService? network = null,
        IApiHealthClient? health = null, ISyncOrchestrator? sync = null)
        => new(network ?? Substitute.For<IConnectivityService>(), _ui, _trips,
        sync ?? Substitute.For<ISyncOrchestrator>(), health ?? Substitute.For<IApiHealthClient>(), Substitute.For<ILogoutService>(),
        Substitute.For<ILogoutDialogService>(), _nav, Substitute.For<ILogger<FishingTripsViewModel>>(), refresh: _visible);

    private AddEditCatchViewModel FirstCatch()
    {
        var form = new AddEditCatchViewModel(_ui, _nav, new(_fish, _trips, new CustomSpeciesStore(_db)), Substitute.For<IPhotoCaptureService>());
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["firstCatch"] = "1" });
        form.Species = "Perch";
        return form;
    }

    /// <summary>Unconfirmed catalogue searches cannot start an outing.</summary>
    [Fact]
    public async Task FirstSave_UnresolvedSearchLeavesNoRows()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var form = FirstCatch();
        form.Picker.Query = "löja";
        await form.SaveCommand.ExecuteAsync(null);
        (await _trips.GetAllAsync(_ct)).Should().BeEmpty();
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>An unknown private identity cannot leave a parent from an implicit first save.</summary>
    [Fact]
    public async Task FirstSave_MissingPrivateChoiceRollsBackParent()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await Assert.ThrowsAsync<TripValidationException>(() => _trips.StartWithCatchAsync(new()
        {
            Species = "gös", CustomSpeciesId = Guid.NewGuid(), CaughtAt = DateTime.UtcNow
        }, _ct));
        (await _trips.GetAllAsync(_ct)).Should().BeEmpty();
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>A child insert failure rolls back the parent and allows retry on the same form.</summary>
    [Fact]
    public async Task FirstSave_RollsBackThenResumesBothRowsOffline()
    {
        var account = Guid.NewGuid();
        await _db.ActivateAsync(account, _ct);
        var form = FirstCatch();
        await _db.Connection.ExecuteAsync("""
            CREATE TRIGGER reject BEFORE INSERT ON CatchLocalEntity BEGIN SELECT RAISE(ABORT,'full'); END
            """);
        await form.SaveCommand.ExecuteAsync(null);
        (await _trips.GetAllAsync(_ct)).Should().BeEmpty();
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        await _ui.Received().DisplayAlertAsync("Save failed", Arg.Any<string>(), "OK");
        await _db.Connection.ExecuteAsync("DROP TRIGGER reject");
        await form.SaveCommand.ExecuteAsync(null);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        var trip = (await _trips.GetAllAsync(_ct)).Should().ContainSingle().Which;
        var fish = (await _fish.GetAllAsync(_ct)).Should().ContainSingle().Which;
        trip.IsActive.Should().BeTrue();
        trip.Name.Should().NotBeNullOrWhiteSpace();
        trip.StartTime.Should().Be(fish.CaughtAt);
        fish.FishingTripLocalId.Should().Be(trip.Id);
        fish.Species.Should().Be("Perch");
        trip.IsDirty.Should().BeTrue();
        fish.IsDirty.Should().BeTrue();
        trip.ClientCreateId.Should().NotBeNull();
        fish.ClientCreateId.Should().NotBeNull();
        var home = Dashboard();
        await home.OnPageAppearingAsync(_ct);
        await home.OnPageAppearingAsync(_ct);
        await _nav.Received(1).GoToAsync($"FishingTripDetailsPage?tripLocalId={trip.Id}", Arg.Any<CancellationToken>());
        home.Trips.Single().CatchCount.Should().Be(1);
        await home.ResumeActiveAsync(_ct);
        await _nav.Received(2).GoToAsync($"FishingTripDetailsPage?tripLocalId={trip.Id}", Arg.Any<CancellationToken>());
    }

    /// <summary>No writes on entry, invalid detail or cancellation.</summary>
    [Fact]
    public async Task IdleLogCatch_CancelLeavesNoRows()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await Dashboard().LogCatchCommand.ExecuteAsync(null);
        await _nav.Received().GoToAsync("AddEditCatchPage?firstCatch=1", Arg.Any<CancellationToken>());
        var form = FirstCatch();
        form.Weight = -1;
        await form.SaveCommand.ExecuteAsync(null);
        await _ui.Received().DisplayAlertAsync("Validation", Arg.Any<string>(), "OK");
        await form.CancelCommand.ExecuteAsync(null);
        (await _trips.GetAllAsync(_ct)).Should().BeEmpty();
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>The transaction rejects a competing outing created while drafting.</summary>
    [Fact]
    public async Task ConcurrentStart_PreservesExistingTrip()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var form = FirstCatch();
        var id = await _trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddHours(-1) }, _ct);
        await form.SaveCommand.ExecuteAsync(null);
        await _ui.Received().DisplayAlertAsync("Validation", Arg.Any<string>(), "OK");
        (await _trips.GetAllAsync(_ct)).Single().Id.Should().Be(id);
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>Start, return from History, log on the same outing and end back at idle.</summary>
    [Fact]
    public async Task StartAndLog_UsesOneTripUntilEnded()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var home = Dashboard();
        await home.AddTripCommand.ExecuteAsync(null);
        await _nav.Received().GoToAsync("AddEditFishingTripPage", Arg.Any<CancellationToken>());
        var start = new AddEditFishingTripViewModel(_ui, _nav, _trips, Substitute.For<IDeviceLocationService>(),
            Substitute.For<ILocationSearchApiClient>(), Substitute.For<ILogger<AddEditFishingTripViewModel>>());
        await start.SaveCommand.ExecuteAsync(null);
        await home.OnPageAppearingAsync(_ct);
        var id = home.Trips.Single().Id;
        await _nav.Received().GoToAsync($"FishingTripDetailsPage?tripLocalId={id}", Arg.Any<CancellationToken>());
        await home.OnPageAppearingAsync(_ct);
        await home.LogCatchCommand.ExecuteAsync(null);
        await _nav.Received().GoToAsync($"AddEditCatchPage?tripLocalId={id}", Arg.Any<CancellationToken>());
        var form = FirstCatch();
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = id });
        form.Species = "Pike";
        await form.SaveCommand.ExecuteAsync(null);
        (await _fish.GetAllAsync(_ct)).Single().FishingTripLocalId.Should().Be(id);
        var details = new FishingTripDetailsViewModel(_ui, _nav, _trips, _fish, Substitute.For<ISyncOrchestrator>(),
            Substitute.For<IPhotoCaptureService>()) { TripLocalIdQuery = id.ToString() };
        await details.LoadAsync(_ct);
        _nav.ClearReceivedCalls();
        await details.EndTripCommand.ExecuteAsync(null);
        await home.OnPageAppearingAsync(_ct);
        await _nav.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
        await _nav.DidNotReceive().GoToAsync(Arg.Is<string>(s => s.StartsWith("FishingTripDetailsPage")), Arg.Any<CancellationToken>());
        home.Trips.Single().IsActive.Should().BeFalse();
    }

    /// <summary>A pending network probe cannot hide a local end from History.</summary>
    [Fact]
    public async Task HistoryDuringRefresh_ShowsCurrentState()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var id = await _trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddHours(-1) }, _ct);
        var network = Substitute.For<IConnectivityService>();
        network.IsInternetAvailable.Returns(true);
        var health = Substitute.For<IApiHealthClient>();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        health.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return pending.Task;
        });
        var home = Dashboard(network, health);
        var first = home.OnPageAppearingAsync(_ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        var trip = (await _trips.GetByIdAsync(id, _ct))!;
        trip.IsActive = false;
        await _trips.UpdateAsync(trip, _ct);
        await home.OnPageAppearingAsync(_ct);
        pending.SetResult(false);
        await first;
        home.Trips.Single().IsActive.Should().BeFalse();
    }

    /// <summary>A fresh sign-in discovers the active outing during the initial download.</summary>
    [Fact]
    public async Task InitialRefresh_ResumesDownloadedActiveTrip()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var network = Substitute.For<IConnectivityService>();
        network.IsInternetAvailable.Returns(true);
        var health = Substitute.For<IApiHealthClient>();
        health.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(true);
        var sync = Substitute.For<ISyncOrchestrator>();
        sync.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ => _trips.SaveFromServerAsync(new()
        {
            Name = "Coast", StartTime = DateTime.UtcNow.AddHours(-1), IsActive = true, ServerId = Guid.NewGuid().ToString()
        }, _ct));
        var home = Dashboard(network, health, sync);
        await home.OnPageAppearingAsync(_ct);
        var id = home.Trips.Single().Id;
        await _nav.Received(1).GoToAsync($"FishingTripDetailsPage?tripLocalId={id}", Arg.Any<CancellationToken>());
    }

    /// <summary>A legacy unknown state requires a decision before starting through Log catch.</summary>
    [Fact]
    public async Task LogCatch_ReviewsUnresolvedHistory()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await _trips.SaveFromServerAsync(new()
        {
            Name = "Review me", StartTime = DateTime.UtcNow.AddDays(-1), ServerId = Guid.NewGuid().ToString()
        }, _ct);
        _ui.DisplayAlertAsync("Resolve previous trips", Arg.Any<string>(), "Review", "Cancel").Returns(true);
        var home = Dashboard();
        await home.OnPageAppearingAsync(_ct);
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        await home.LogCatchCommand.ExecuteAsync(null);
        var id = home.Trips.Single().Id;
        await _nav.Received(1).GoToAsync($"FishingTripDetailsPage?tripLocalId={id}", Arg.Any<CancellationToken>());
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>A delayed catch download updates the already open outing after an interrupted pull.</summary>
    [Theory]
    [InlineData("visible")]
    [InlineData("cancelBeforeCommit")]
    [InlineData("editor")]
    [InlineData("reactivated")]
    [InlineData("history")]
    [InlineData("otherTrip")]
    public async Task ResumedDetails_RefreshesAfterDelayedDownload(string destination)
    {
        var user = Guid.NewGuid();
        await _db.ActivateAsync(user, _ct);
        var start = DateTime.UtcNow.AddHours(-1);
        await _trips.SaveFromServerAsync(new()
        {
            Name = "Coast", StartTime = start, PlannedEndTime = start.AddHours(2), IsActive = true, ServerId = Guid.NewGuid().ToString()
        }, _ct);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(user, _ct);
        var trip = (await _trips.GetAllAsync(_ct)).Single();
        var details = new FishingTripDetailsViewModel(_ui, _nav, _trips, _fish, Substitute.For<ISyncOrchestrator>(),
            Substitute.For<IPhotoCaptureService>(), refresh: _visible);
        _nav.GoToAsync($"FishingTripDetailsPage?tripLocalId={trip.Id}", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            details.TripLocalIdQuery = trip.Id.ToString();
            return details.OnPageAppearingAsync(_ct);
        });
        var network = Substitute.For<IConnectivityService>();
        network.IsInternetAvailable.Returns(true);
        var health = Substitute.For<IApiHealthClient>();
        health.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(true);
        var sync = Substitute.For<ISyncOrchestrator>();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.SetResult();
            return pending.Task;
        });
        var home = Dashboard(network, health, sync);
        var refresh = home.OnPageAppearingAsync(_ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        details.Name.Should().Be("Coast");
        details.PlanLabel.Should().StartWith("Planned end ·");
        details.CatchesCount.Should().Be(0);
        if (destination == "cancelBeforeCommit")
            await CancelBeforeCommitAsync(details, trip.Id);
        await _fish.SaveFromServerAsync(new()
        {
            FishingTripLocalId = trip.Id, FishingTripServerId = trip.ServerId, Species = "Pike",
            ServerId = Guid.NewGuid().ToString(), CaughtAt = start.AddMinutes(10)
        }, _ct);
        await ChangeDestinationAsync(destination, details, home, user);
        _nav.ClearReceivedCalls();
        pending.SetResult();
        await refresh;
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        if (destination is "visible" or "cancelBeforeCommit")
        {
            home.Trips.Single().CatchCount.Should().Be(1);
            details.CatchesCount.Should().Be(1);
            details.Catches.Single().Species.Should().Be("Pike");
        }
        else
            details.CatchesCount.Should().Be(0);
    }

    private async Task CancelBeforeCommitAsync(FishingTripDetailsViewModel details, int tripId)
    {
        await details.AddCatchCommand.ExecuteAsync(null);
        await _nav.Received().GoToAsync(AppRoutes.NewCatch(tripId), Arg.Any<CancellationToken>());
        details.OnPageDisappearing();
        var editor = new AddEditCatchViewModel(_ui, _nav, new(_fish, _trips, new CustomSpeciesStore(_db)), Substitute.For<IPhotoCaptureService>());
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = tripId.ToString() });
        await editor.CancelCommand.ExecuteAsync(null);
        await _nav.Received().GoToAsync("..", Arg.Any<CancellationToken>());
        await details.OnPageAppearingAsync(_ct);
        details.CatchesCount.Should().Be(0);
    }

    private async Task ChangeDestinationAsync(string destination, FishingTripDetailsViewModel details,
        FishingTripsViewModel home, Guid user)
    {
        switch (destination)
        {
            case "otherTrip":
                var id = await _trips.AddAsync(new()
                {
                    Name = "Earlier", StartTime = DateTime.UtcNow.AddDays(-1), IsActive = false
                }, _ct);
                details.TripLocalIdQuery = id.ToString();
                await details.LoadAsync(_ct);
                await _fish.SaveFromServerAsync(new()
                {
                    FishingTripLocalId = id, Species = "Should stay hidden", CaughtAt = DateTime.UtcNow
                }, _ct);
                break;
            case "reactivated":
                await _db.CloseAsync(_ct);
                await _db.ActivateAsync(user, _ct);
                break;
            case "editor":
                await details.AddCatchCommand.ExecuteAsync(null);
                details.OnPageDisappearing();
                break;
            case "history":
                await details.ReturnToTripsCommand.ExecuteAsync(null);
                details.OnPageDisappearing();
                await home.OnPageAppearingAsync(_ct);
                break;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync();
        _root.Delete(true);
    }
}
