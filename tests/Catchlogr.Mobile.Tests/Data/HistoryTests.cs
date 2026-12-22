using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>A synthetic season stored in disposable account databases.</summary>
public sealed class HistoryTests : IAsyncDisposable
{
    private const string Zander = "urn:lsid:dyntaxa.se:Taxon:206199";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly CatchLocalRepository _fish;
    private readonly TripRefresh _refresh;
    private readonly IAppNavigator _nav = Substitute.For<IAppNavigator>();
    private readonly IAppInteraction _ui = Substitute.For<IAppInteraction>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _custom = Guid.NewGuid();
    private static readonly DateTime Midnight = new(2025, 6, 12, 0, 0, 0, DateTimeKind.Local);

    /// <summary>Share the real account lifetime across dashboard and detail views.</summary>
    public HistoryTests()
    {
        var session = new AccountSession();
        _refresh = new(session);
        _db = new(new() { RootDirectory = _root.FullName }, session);
        _trips = new(_db);
        _fish = new(_db);
        _ui.When(x => x.BeginInvokeOnMainThread(Arg.Any<Action>())).Do(c => c.Arg<Action>()());
    }

    private FishingTripsViewModel Dashboard(SpeciesPickerViewModel? picker = null) => new(Substitute.For<IConnectivityService>(), _ui,
        new(_trips, picker ?? new(new CustomSpeciesStore(_db), _ui, new SpeciesPreferences(_db))),
        Substitute.For<ISyncOrchestrator>(), Substitute.For<IApiHealthClient>(), Substitute.For<ILogoutService>(),
        Substitute.For<ILogoutDialogService>(), _nav, Substitute.For<ILogger<FishingTripsViewModel>>(), _refresh);

    /// <summary>A cancelled dashboard stops after the in-flight SQLite read even if it returns normally.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringPickerRead(bool cancelDuringChoices)
    {
        await _db.ActivateAsync(_user, _ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var choices = Substitute.For<ICustomSpeciesStore>();
        var preferences = Substitute.For<ISpeciesPreferences>();
        var scope = _db.Connection;
        choices.Scope.Returns(scope);
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (cancelDuringChoices) stop.Cancel();
            return new List<CustomSpeciesDto>();
        });
        preferences.ReadAsync(scope, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            stop.Cancel();
            return new List<SpeciesPreference>();
        });
        var home = Dashboard(new(choices, _ui, preferences));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => home.OnPageAppearingAsync(stop.Token));
        await choices.Received(1).ListAsync(stop.Token);
        if (cancelDuringChoices)
            await preferences.DidNotReceiveWithAnyArgs().ReadAsync(scope, _ct);
        else
            await preferences.Received(1).ReadAsync(scope, stop.Token);
        home.History.Picker.CanFavourite.Should().BeFalse();
    }

    private async Task SeasonAsync()
    {
        await _db.ActivateAsync(_user, _ct);
        await new CustomSpeciesStore(_db).AddAsync(new(_custom, "gös"), _ct);
        var store = new TallyStore(_db);
        var trip = new FishingTripLocalEntity
        {
            Name = "Dusk", LocationName = "Willow Lake", Note = "By the reeds", StartTime = Midnight.AddMinutes(-1).ToUniversalTime()
        };
        var id = await _trips.AddAsync(trip, _ct);
        var key = new TallyKey(id, Zander, null);
        var source = Guid.NewGuid();
        await store.SetAsync(_db.Connection, key, true, _ct);
        await store.TapAsync(_db.Connection, key, new(source, null, new(3, QuickBatch.Unknown)), _ct);
        await store.AttachAsync(_db.Connection, key, new()
        {
            ClientCreateId = Guid.NewGuid(), FishingTripLocalId = id, Species = "gös", SpeciesId = Zander,
            DetailOf = source, CaughtAt = Midnight.ToUniversalTime()
        }, _ct);
        trip.IsActive = false;
        await _trips.UpdateAsync(trip, _ct);
        var blank = new FishingTripLocalEntity { Name = "Blank", StartTime = Midnight.ToUniversalTime(), LocationName = "Willow Lake" };
        await _trips.AddAsync(blank, _ct);
        await store.SetAsync(_db.Connection, new(blank.Id, Zander, null), true, _ct);
        blank.IsActive = false;
        await _trips.UpdateAsync(blank, _ct);
        await DetailAsync("Old", 1, null, new());
        await DetailAsync("Private", 2, "Willow Lake", new() { CustomSpeciesId = _custom });
        await DetailAsync("Bay", 3, "East Bay", new() { SpeciesId = Zander });
    }

    private async Task DetailAsync(string name, int days, string? water, CatchLocalEntity fish)
    {
        var start = Midnight.AddDays(days).ToUniversalTime();
        var id = await _trips.AddAsync(new() { Name = name, StartTime = start, LocationName = water, IsActive = false }, _ct);
        fish.FishingTripLocalId = id;
        fish.Species = "gös";
        fish.CaughtAt = start;
        await _fish.AddAsync(fish, _ct);
    }

    /// <summary>Dates use the local start even when a converted fish was caught the next day.</summary>
    [Fact]
    public async Task FilterSeasonAfterOfflineRestart()
    {
        await SeasonAsync();
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
        var home = Dashboard();
        await home.OnPageAppearingAsync(_ct);
        var history = home.History;
        history.Results.Select(x => x.CatchCount).Should().Equal(1, 1, 1, 0, 3);
        history.Water = " willow ";
        history.From = "2025-06-12";
        history.Results.Single().Name.Should().Be("Blank");
        history.Through = "2025-06-14";
        history.Results.Select(x => x.Name).Should().Equal("Private", "Blank");
        history.Picker.Query = "Sander lucioperca";
        await history.Picker.SelectCommand.ExecuteAsync(history.Picker.Results.Single());
        history.Results.Should().BeEmpty();
        history.From = "2025-06-11";
        history.Results.Single().Status.Should().Be("Ended · time unknown");
        history.ResetCommand.Execute(null);
        history.Results.Should().HaveCount(5);
    }

    /// <summary>Prioritised private choices stay separate from the catalogue and unidentified text.</summary>
    [Fact]
    public async Task ReusedDashboardClearsPrivateChoicesAndResults()
    {
        await SeasonAsync();
        await new SpeciesPreferences(_db).UpdateAsync(_db.Connection, $"private:{_custom:N}", true, _ct);
        var home = Dashboard();
        await home.OnPageAppearingAsync(_ct);
        var history = home.History;
        var picker = history.Picker;
        picker.Results.First().Favourite.Should().BeTrue();
        await picker.SelectCommand.ExecuteAsync(picker.Results.First());
        history.ToggleCommand.Execute(null);
        history.Water = "Willow";
        var saved = history.Results.Single();
        saved.Name.Should().Be("Private");
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        history.Results.Should().BeEmpty();
        picker.Selection.Should().BeNull();
        history.Water.Should().BeEmpty();
        history.Editing.Should().BeFalse();
        await DetailAsync("Second", 0, null, new());
        await home.OnPageAppearingAsync(_ct);
        history.Results.Single().Name.Should().Be("Second");
        picker.Query = "gös";
        picker.Results.Should().OnlyContain(x => x.Private == null);
        await home.SelectTripCommand.ExecuteAsync(saved);
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>Inspect timing and notes then return to the same selection after editing a catch.</summary>
    [Fact]
    public async Task DrillDownAndRecalculate()
    {
        await SeasonAsync();
        var home = Dashboard();
        await home.OnPageAppearingAsync(_ct);
        var history = home.History;
        history.Picker.Query = "zander";
        await history.Picker.SelectCommand.ExecuteAsync(history.Picker.Results.Single(r => r.Fish?.Id == Zander));
        history.Results.Select(x => x.Name).Should().Equal("Bay", "Dusk");
        var dusk = history.Results.Last();
        await home.SelectTripCommand.ExecuteAsync(dusk);
        await _nav.Received().GoToAsync(AppRoutes.TripDetails(dusk.Id), Arg.Any<CancellationToken>());
        var choices = new CustomSpeciesStore(_db);
        var panel = new TallyPanel(new TallyStore(_db), choices, new(choices, _ui), _ui, Substitute.For<ILogger<TallyPanel>>());
        var details = new FishingTripDetailsViewModel(_ui, _nav, _trips, _fish, Substitute.For<ISyncOrchestrator>(),
            Substitute.For<IPhotoCaptureService>(), _refresh, panel) { TripLocalIdQuery = dusk.Id.ToString() };
        await details.OnPageAppearingAsync(_ct);
        details.Note.Should().Be("By the reeds");
        details.CatchesCount.Should().Be(3);
        panel.Rows.Single().Sources.Single().Label.Should().Contain("Time unknown").And.Contain("2 left");
        await _fish.DeleteAsync(details.Catches.Single().Id, _ct);
        await details.ReturnToTripsCommand.ExecuteAsync(null);
        details.OnPageDisappearing();
        await home.OnPageAppearingAsync(_ct);
        history.Results.Select(x => x.CatchCount).Should().Equal(1, 2);
        var bay = (await _fish.GetAllAsync(_ct)).Single(x => x.FishingTripLocalId == history.Results.First().Id);
        bay.SpeciesId = null;
        bay.CustomSpeciesId = _custom;
        await _fish.UpdateAsync(bay, _ct);
        await home.OnPageAppearingAsync(_ct);
        history.Results.Single().Name.Should().Be("Dusk");
        history.ResetCommand.Execute(null);
        history.From = "2025-06-13";
        var old = history.Results.Single();
        old.LocationName.Should().BeNull();
        details.TripLocalIdQuery = old.Id.ToString();
        await details.OnPageAppearingAsync(_ct);
        details.Catches.Single().Identification.Should().Be("Unidentified");
        details.Catches.Single().Species.Should().Be("gös");
    }

    /// <summary>Invalid ranges and notes cannot silently broaden a search.</summary>
    [Fact]
    public async Task RequireOrderedLocalDatesAndNamedPlace()
    {
        await SeasonAsync();
        var home = Dashboard();
        await home.OnPageAppearingAsync(_ct);
        var history = home.History;
        history.Water = "reeds";
        history.Results.Should().BeEmpty();
        history.Water = "";
        history.Through = "2025-06-12";
        history.Results.Should().BeEmpty();
        history.From = "2025-06-13";
        history.Results.Should().BeEmpty();
        history.From = "2025-02-30";
        history.Summary.Should().Contain("YYYY-MM-DD");
        history.From = "2025-06-11";
        history.Results.Select(x => x.Name).Should().Equal("Blank", "Dusk");
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync();
        _root.Delete(true);
    }
}
