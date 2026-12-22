using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Mobile.Core;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Entities;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Contracts.CatchDTOs;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.Extensions;
using System.Net;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Exercises the real foreground controller, account gate, reconciliation and SQLite.</summary>
public sealed class SaveRetryTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly Guid _user = Guid.NewGuid();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly ServiceProvider _services;
    private readonly IFishingTripLocalRepository _trips;
    private readonly ILocalDatabase _db;
    private readonly SaveRetry _retry;
    private readonly IFishingTripApiClient _api = Substitute.For<IFishingTripApiClient>();
    private readonly List<string> _posted = [];
    private readonly Dictionary<string, HttpStatusCode> _errors = [];
    private TimerCallback? _tick;
    private TimeSpan _delay;

    /// <summary>Capture one-shot callbacks so tests can fire them without waiting on wall time.</summary>
    public SaveRetryTests()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>())
            .Returns(call =>
            {
                _tick = call.ArgAt<TimerCallback>(0);
                _delay = call.ArgAt<TimeSpan>(2);
                return Substitute.For<ITimer>();
            });
        var ui = Substitute.For<IAppInteraction>();
        ui.When(x => x.BeginInvokeOnMainThread(Arg.Any<Action>())).Do(call => call.Arg<Action>()());
        _api.CreateAsync(Arg.Any<CreateFishingTripRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Create(call.Arg<CreateFishingTripRequest>()));
        _api.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        var catches = Substitute.For<ICatchApiClient>();
        catches.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        var privateApi = Substitute.For<ICustomSpeciesApi>();
        privateApi.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        var tallyApi = Substitute.For<ITallyApi>();
        tallyApi.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _services = new ServiceCollection()
            .AddMobileCore(new() { Database = new() { RootDirectory = _root } }, new("https://example.test"))
            .AddSingleton(privateApi)
            .AddSingleton(tallyApi)
            .AddSingleton(clock).AddSingleton(ui).AddSingleton(_api).AddSingleton(catches)
            .AddSingleton(Substitute.For<IPhotoApiClient>()).BuildServiceProvider();
        _retry = _services.GetRequiredService<SaveRetry>();
        _db = _services.GetRequiredService<ILocalDatabase>();
        _trips = _services.GetRequiredService<IFishingTripLocalRepository>();
    }

    /// <summary>Restart after only the trip committed. The first automatic sync must update the open page.</summary>
    [Fact]
    public async Task Tally_FirstReconnectAfterPartialDownloadRefreshesVisibleTotals()
    {
        await _db.ActivateAsync(_user, _ct);
        var now = DateTime.UtcNow;
        var parent = Guid.NewGuid();
        var trip = new FishingTripResponse(parent, "Lake", null, null, null, null, null, now.AddHours(-1), null,
            null, now, now, null, null, null, null, null, null, null, null, null, true);
        _api.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([trip]);
        await _services.GetRequiredService<IFishingTripSyncService>().SyncAsync(_ct);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
        var id = (await _trips.GetAllAsync(_ct)).Single().Id;
        var local = _services.GetRequiredService<ICatchLocalRepository>();
        var panel = _services.GetRequiredService<TallyPanel>();
        var details = new FishingTripDetailsViewModel(_services.GetRequiredService<IAppInteraction>(),
            Substitute.For<IAppNavigator>(), _trips, local, _services.GetRequiredService<ISyncOrchestrator>(),
            Substitute.For<IPhotoCaptureService>(), _services.GetRequiredService<TripRefresh>(), panel)
        {
            TripLocalIdQuery = id.ToString()
        };
        await details.OnPageAppearingAsync(_ct);
        await panel.OpenCommand.ExecuteAsync(null);
        panel.Picker.Query = "gös";
        await panel.Picker.SelectCommand.ExecuteAsync(panel.Picker.Results.First());
        await panel.AddCommand.ExecuteAsync(null);
        panel.Rows.Should().ContainSingle().Which.Total.Should().Be(0);
        details.CatchesCount.Should().Be(0);

        const string zander = "urn:lsid:dyntaxa.se:Taxon:206199";
        const string pike = "urn:lsid:dyntaxa.se:Taxon:206139";
        var fish = new CatchResponse(Guid.NewGuid(), parent, "gös", null, null, null, null,
            now, now, null, null, null, null, SpeciesId: zander);
        _services.GetRequiredService<ICatchApiClient>().GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([fish]);
        var api = _services.GetRequiredService<ITallyApi>();
        api.SaveAsync(Arg.Any<TallyDto>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<TallyDto>());
        api.ListAsync(Arg.Any<CancellationToken>()).Returns([new TallyDto(Guid.NewGuid(), parent, pike, null, 1, false)]);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        (await local.GetByTripIdAsync(id, _ct)).Should().ContainSingle().Which.SpeciesId.Should().Be(zander);
        (await _services.GetRequiredService<ITallyStore>().ListAsync(id, _ct)).Should().HaveCount(2);
        details.CatchesCount.Should().Be(1);
        panel.Rows.Single(r => r.SpeciesId == zander).Total.Should().Be(1);
        panel.Rows.Single(r => r.SpeciesId == pike).Total.Should().Be(0);
    }

    /// <summary>A lone tally retries on reconnect. An older response cannot clear a removal.</summary>
    [Fact]
    public async Task Tally_RetryAfterLateReplyKeepsRemoval()
    {
        await _db.ActivateAsync(_user, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        var sync = _services.GetRequiredService<ISyncOrchestrator>();
        await sync.SyncAsync(_ct);
        var store = _services.GetRequiredService<ITallyStore>();
        var api = _services.GetRequiredService<ITallyApi>();
        const string pike = "urn:lsid:dyntaxa.se:Taxon:206139";
        await store.SetAsync(_db.Connection, new(trip, pike, null), true, _ct);
        var sent = new TaskCompletionSource<TallyDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<TallyDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.SaveAsync(Arg.Any<TallyDto>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.TrySetResult(call.Arg<TallyDto>());
            return reply.Task;
        });
        var uploading = sync.SyncAsync(_ct);
        var first = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await store.SetAsync(_db.Connection, new(trip, pike, null), false, _ct);
        reply.SetResult(first);
        await uploading;
        (await store.PendingAsync(_ct)).Should().ContainSingle().Which.IsDeleted.Should().BeTrue();
        api.ListAsync(Arg.Any<CancellationToken>()).Returns([first]);
        api.SaveAsync(Arg.Any<TallyDto>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<TallyDto>());
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        (await store.PendingAsync(_ct)).Should().BeEmpty();
        (await store.ListAsync(trip, _ct)).Should().BeEmpty();
        await api.Received().SaveAsync(first with { Removed = true, Revision = 2 }, Arg.Any<CancellationToken>());
    }

    private FishingTripResponse Create(CreateFishingTripRequest trip)
    {
        _posted.Add(trip.Name);
        if (_errors.TryGetValue(trip.Name, out var status))
            throw new HttpRequestException("Injected failure", null, status);
        var now = DateTime.UtcNow;
        return new(Guid.NewGuid(), trip.Name, null, null, null, null, null, trip.StartTime, trip.EndTime, null,
            now, now, null, null, null, null, null, null, null, null, trip.ClientCreateId, trip.IsActive);
    }

    private async Task AdvanceAsync(int seconds)
    {
        _delay.Should().Be(TimeSpan.FromSeconds(seconds));
        var tick = Interlocked.Exchange(ref _tick, null);
        tick.Should().NotBeNull();
        tick!(null);
        await _retry.CurrentRun.WaitAsync(_ct);
    }

    /// <summary>Network events wake the visible app. Resuming samples changes missed while stopped.</summary>
    [Fact]
    public async Task ReconnectAndResume_IndependentlyRecoverWithoutRoutineFeedback()
    {
        var network = Substitute.For<IConnectivityService>();
        var foreground = new ForegroundSync(network, _retry);
        var visibleProblems = new List<string>();
        _retry.PropertyChanged += (_, _) =>
        {
            if (_retry.HasProblem) visibleProblems.Add(_retry.Problem);
        };
        foreground.Start();
        await _db.ActivateAsync(_user, _ct);
        await _trips.AddAsync(new() { Name = "Lake", IsActive = false }, _ct);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
        _tick.Should().BeNull();
        network.IsInternetAvailable.Returns(true);
        network.ConnectivityChanged += Raise.Event();
        await AdvanceAsync(1);
        _posted.Should().Equal("Lake");
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();

        network.IsInternetAvailable.Returns(false);
        network.ConnectivityChanged += Raise.Event();
        await _trips.AddAsync(new() { Name = "River" }, _ct);
        _tick.Should().BeNull();
        foreground.Stop();
        network.IsInternetAvailable.Returns(true);
        network.ConnectivityChanged += Raise.Event();
        _tick.Should().BeNull();
        foreground.Start();
        await AdvanceAsync(1);
        foreground.Stop();
        _posted.Should().Equal("Lake", "River");
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();
        visibleProblems.Should().BeEmpty();
        _retry.HasProblem.Should().BeFalse();
    }

    /// <summary>One unavailable dependency defers the whole catch batch and retries without edits.</summary>
    [Theory]
    [InlineData(false, "visible")]
    [InlineData(true, "visible")]
    [InlineData(false, "leave")]
    [InlineData(false, "open")]
    public async Task PrivateListFailure_FreshAccountRetriesMixedBatchWithoutDirtyRows(bool interruptRetry, string page)
    {
        await _db.ActivateAsync(_user, _ct);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        var now = DateTime.UtcNow;
        var parent = Guid.NewGuid();
        var trip = new FishingTripResponse(parent, "Lake", null, null, null, null, null, now.AddHours(-1), null,
            null, now, now, null, null, null, null, null, null, null, null, null, true);
        _api.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([trip]);
        var choice = new CustomSpeciesDto(Guid.NewGuid(), "Local");
        var api = _services.GetRequiredService<ICustomSpeciesApi>();
        var failure = new HttpRequestException("Temporary", null, HttpStatusCode.ServiceUnavailable);
        api.ListAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<List<CustomSpeciesDto>>(failure), Task.FromResult(new List<CustomSpeciesDto> { choice }));
        var plain = new CatchResponse(Guid.NewGuid(), parent, "Pike", null, null, null, null, now, now, null, null, null, null);
        var custom = plain with { Id = Guid.NewGuid(), Species = choice.Name, CustomSpeciesId = choice.Id };
        var remote = _services.GetRequiredService<ICatchApiClient>();
        var batch = Task.FromResult(new List<CatchResponse> { plain, custom });
        remote.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(batch, interruptRetry ? Task.FromException<List<CatchResponse>>(failure) : batch, batch);
        var local = _services.GetRequiredService<ICatchLocalRepository>();
        var metadata = _services.GetRequiredService<ISyncMetadataRepository>();
        var sync = _services.GetRequiredService<ISyncOrchestrator>();
        await sync.RefreshAsync(_ct);
        (await _trips.GetAllAsync(_ct)).Should().ContainSingle();
        (await local.GetAllAsync(_ct)).Should().BeEmpty();
        (await metadata.GetLastSyncAsync(Sync.SyncEntityType.Catch, _ct)).Should().BeNull();
        _retry.Problem.Should().Contain("incomplete");
        var navigator = Substitute.For<IAppNavigator>();
        var details = new FishingTripDetailsViewModel(_services.GetRequiredService<IAppInteraction>(), navigator,
            _trips, local, sync, Substitute.For<IPhotoCaptureService>(), _services.GetRequiredService<TripRefresh>())
        {
            TripLocalIdQuery = (await _trips.GetAllAsync(_ct)).Single().Id.ToString()
        };
        await PrepareDetailsAsync(page, details, api, choice);
        long? countWhenCleared = null;
        _retry.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SaveRetry.HasProblem) && !_retry.HasProblem)
                countWhenCleared = details.CatchesCount;
        };
        await AdvanceAsync(2);
        if (interruptRetry)
        {
            (await local.GetAllAsync(_ct)).Should().BeEmpty();
            details.Retry!.HasProblem.Should().BeTrue();
            details.CatchesCount.Should().Be(0);
            await AdvanceAsync(4);
        }
        (await metadata.GetLastSyncAsync(Sync.SyncEntityType.Catch, _ct)).Should().Be(now);
        (await local.GetAllAsync(_ct)).Should().HaveCount(2);
        details.Retry!.HasProblem.Should().BeFalse();
        countWhenCleared.Should().Be(page == "leave" ? 0 : 2);
        details.CatchesCount.Should().Be(countWhenCleared!.Value);
        if (page != "leave")
            details.Catches.Should().ContainSingle(c => c.CustomSpeciesId == choice.Id);
        await navigator.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        await sync.RefreshAsync(_ct);
        var saved = await local.GetAllAsync(_ct);
        saved.Should().HaveCount(2).And.ContainSingle(row => row.CustomSpeciesId == choice.Id);
        _retry.HasProblem.Should().BeFalse();
        _tick.Should().BeNull();
    }

    private async Task PrepareDetailsAsync(string page, FishingTripDetailsViewModel details,
        ICustomSpeciesApi api, CustomSpeciesDto choice)
    {
        if (page == "open")
        {
            api.ListAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                await details.OnPageAppearingAsync(_ct);
                return new List<CustomSpeciesDto> { choice };
            });
            return;
        }
        await details.OnPageAppearingAsync(_ct);
        details.CatchesCount.Should().Be(0);
        if (page == "leave")
            api.When(x => x.ListAsync(Arg.Any<CancellationToken>())).Do(_ => details.OnPageDisappearing());
    }

    /// <summary>Incomplete refresh state and scheduled retries belong only to the old activation.</summary>
    [Fact]
    public async Task PrivateListFailure_AccountSwitchClearsRefreshWork()
    {
        await _db.ActivateAsync(_user, _ct);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        var api = _services.GetRequiredService<ICustomSpeciesApi>();
        api.ListAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<List<CustomSpeciesDto>>(new HttpRequestException("Temporary")));
        await _services.GetRequiredService<ISyncOrchestrator>().RefreshAsync(_ct);
        _retry.HasProblem.Should().BeTrue();
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await AdvanceAsync(1);
        _retry.HasProblem.Should().BeFalse();
        _tick.Should().BeNull();
        await api.Received(1).ListAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>A standalone choice retries transient failures and pauses a rejected create.</summary>
    [Fact]
    public async Task PrivateCreation_RetriesUntilConfirmedOrRejected()
    {
        await _db.ActivateAsync(_user, _ct);
        var store = _services.GetRequiredService<ICustomSpeciesStore>();
        var api = _services.GetRequiredService<ICustomSpeciesApi>();
        var choice = new CustomSpeciesDto(Guid.NewGuid(), "Local");
        await store.AddAsync(choice, _ct);
        var status = HttpStatusCode.ServiceUnavailable;
        api.CreateAsync(choice, Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromException<CustomSpeciesDto>(new HttpRequestException("Failed", null, status)));
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        status = HttpStatusCode.Conflict;
        await AdvanceAsync(2);
        _retry.HasProblem.Should().BeTrue();
        _tick.Should().BeNull();
        (await store.PendingAsync(_ct)).Should().ContainSingle();
        api.CreateAsync(choice, Arg.Any<CancellationToken>()).Returns(choice);
        await _services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        (await store.PendingAsync(_ct)).Should().BeEmpty();
        _retry.HasProblem.Should().BeFalse();
    }

    /// <summary>Reopening offline must rediscover the pending row even without a new edit.</summary>
    [Fact]
    public async Task OfflineRestart_Reconnect_BackoffAndRecovery()
    {
        await _db.ActivateAsync(_user, _ct);
        await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
        _tick.Should().BeNull();
        _errors["Lake"] = HttpStatusCode.ServiceUnavailable;
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        _retry.HasProblem.Should().BeFalse();
        foreach (var seconds in new[] { 2, 4, 8, 16, 30 })
            await AdvanceAsync(seconds);
        _retry.HasProblem.Should().BeTrue();
        _errors.Clear();
        await AdvanceAsync(30);
        _retry.HasProblem.Should().BeFalse();
        _tick.Should().BeNull();
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();
        (await _trips.GetAllAsync(_ct)).Should().ContainSingle().Which.ServerId.Should().NotBeNull();
    }

    /// <summary>Retry the unavailable row independently of an unchanged rejected row.</summary>
    [Fact]
    public async Task PartialFailure_ContinuesOtherSavesAndAllowsManualRecovery()
    {
        _retry.SetAvailable(true);
        await _db.ActivateAsync(_user, _ct);
        await AdvanceAsync(1);
        _errors["Invalid"] = HttpStatusCode.BadRequest;
        _errors["Busy"] = HttpStatusCode.TooManyRequests;
        foreach (var name in new[] { "Invalid", "Busy", "OK" })
            await _trips.AddAsync(new() { Name = name, IsActive = false }, _ct);
        await AdvanceAsync(1);
        _retry.Problem.Should().Contain("Invalid");
        _errors.Clear();
        await AdvanceAsync(2);
        _posted.Should().Equal("Invalid", "Busy", "OK", "Busy");
        _tick.Should().BeNull();
        (await _trips.GetDirtyAsync(_ct)).Should().ContainSingle().Which.Name.Should().Be("Invalid");
        var sync = _services.GetRequiredService<ISyncOrchestrator>();
        await sync.RefreshAsync(_ct);
        _posted.Should().HaveCount(4);
        await sync.SyncAsync(_ct);
        _retry.HasProblem.Should().BeFalse();
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>Correcting a rejected catch unblocks its revision and the subsequent linked PUT.</summary>
    [Fact]
    public async Task EditRejectedCatch_ReconcilesWithoutAnotherPageRefresh()
    {
        var local = _services.GetRequiredService<ICatchLocalRepository>();
        var remote = _services.GetRequiredService<ICatchApiClient>();
        await _db.ActivateAsync(_user, _ct);
        _retry.SetAvailable(true);
        var parent = await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        await AdvanceAsync(1);
        var trip = Guid.Parse((await _trips.GetByIdAsync(parent, _ct))!.ServerId!);
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var reply = new CatchResponse(id, trip, "Pike", null, null, null, null, now, now, null, null, null, null);
        remote.CreateAsync(trip, Arg.Any<CreateCatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<CreateCatchRequest>().Species == "Invalid"
                ? throw new HttpRequestException("Rejected", null, HttpStatusCode.UnprocessableEntity)
                : reply);
        remote.UpdateAsync(id, Arg.Any<UpdateCatchRequest>(), Arg.Any<CancellationToken>()).Returns(reply);
        var key = await local.AddAsync(new() { FishingTripLocalId = parent, Species = "Invalid", CaughtAt = now }, _ct);
        await AdvanceAsync(1);
        _retry.Problem.Should().Contain("Invalid");
        _tick.Should().BeNull();
        var edit = (await local.GetByIdAsync(key, _ct))!;
        edit.Species = "Pike";
        await local.UpdateAsync(edit, _ct);
        await AdvanceAsync(1);
        await AdvanceAsync(2);
        (await local.GetDirtyAsync(_ct)).Should().BeEmpty();
        (await local.GetAllAsync(_ct)).Should().ContainSingle().Which.Species.Should().Be("Pike");
        _retry.HasProblem.Should().BeFalse();
    }

    /// <summary>Authentication failures during optional work must stop even a clean refresh.</summary>
    [Theory]
    [InlineData(true, HttpStatusCode.Unauthorized)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable)]
    public async Task OptionalRequest_OnlyUnauthorizedRequiresLogin(bool weather, HttpStatusCode status)
    {
        await _db.ActivateAsync(_user, _ct);
        var parent = Guid.NewGuid();
        await _trips.SaveFromServerAsync(new()
        {
            Name = "Lake", ServerId = parent.ToString(), IsDirty = false, Latitude = 1, Longitude = 1
        }, _ct);
        var exception = new HttpRequestException("Injected failure", null, status);
        var remote = _services.GetRequiredService<ICatchApiClient>();
        var photos = _services.GetRequiredService<IPhotoApiClient>();
        if (weather)
            _api.RetryWeatherEnrichmentAsync(parent, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<FishingTripResponse?>(exception));
        else
            FailPhotoDownload(remote, photos, parent, exception);

        var sync = _services.GetRequiredService<ISyncOrchestrator>();
        await sync.RefreshAsync(_ct);
        var expired = status == HttpStatusCode.Unauthorized;
        _retry.HasProblem.Should().Be(expired);
        _retry.NeedsLogin.Should().Be(expired);
        if (expired)
        {
            _retry.Problem.Should().Contain("sign back in");
            await sync.RefreshAsync(_ct);
            await _api.Received(1).GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        }
        await remote.Received(weather && expired ? 0 : 1)
            .GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        if (!weather)
            await photos.Received(expired ? 1 : 2).DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();
    }

    private static void FailPhotoDownload(ICatchApiClient remote, IPhotoApiClient photos, Guid parent, Exception error)
    {
        var now = DateTime.UtcNow;
        var fish = new CatchResponse(Guid.NewGuid(), parent, "Perch", null, null, "/api/photos/1", null,
            now, now, null, null, null, null);
        remote.GetModifiedSinceAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([fish, fish with { Id = Guid.NewGuid(), PhotoUrl = "/api/photos/2" }]);
        photos.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(error));
    }

    /// <summary>Cancellation before any edit must leave both tables and the scheduler untouched.</summary>
    [Fact]
    public async Task CancelledWrites_DoNotMutateOrSchedule()
    {
        await _db.ActivateAsync(_user, _ct);
        var catches = _services.GetRequiredService<ICatchLocalRepository>();
        var trip = new FishingTripLocalEntity { Name = "Lake" };
        trip.IsDirty = false;
        await _trips.SaveFromServerAsync(trip, _ct);
        var fish = new CatchLocalEntity { FishingTripLocalId = trip.Id, Species = "Pike", IsDirty = false };
        await catches.SaveFromServerAsync(fish, _ct);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        var cancelled = new CancellationToken(true);
        trip.Name = "Edited";
        fish.Species = "Edited";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _trips.AddAsync(new(), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catches.AddAsync(new(), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _trips.UpdateAsync(trip, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catches.UpdateAsync(fish, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _trips.DeleteAsync(trip.Id, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catches.DeleteAsync(fish.Id, cancelled));
        (await _trips.GetAllAsync(_ct)).Should().ContainSingle().Which.Name.Should().Be("Lake");
        (await catches.GetAllAsync(_ct)).Should().ContainSingle().Which.Species.Should().Be("Pike");
        _tick.Should().BeNull();
    }

    /// <summary>A cancellation after the insert must not suppress notification of a successful commit.</summary>
    [Fact]
    public async Task CancellationAfterInsert_StillSchedulesCommittedWork()
    {
        await _db.ActivateAsync(_user, _ct);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        await _db.WriteAsync(db =>
        {
            db.Insert(new FishingTripLocalEntity
            {
                IsActive = true, Name = "Committed", ClientCreateId = Guid.NewGuid(), LocalRevision = 1, IsDirty = true
            });
            source.Cancel();
        }, source.Token);
        await AdvanceAsync(1);
        _posted.Should().Equal("Committed");
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>A failed health probe explains why retry did not run. The next retry can succeed.</summary>
    [Fact]
    public async Task RetryRejectedEdit_UnhealthyThenHealthy_ExplainsAndClears()
    {
        await _db.ActivateAsync(_user, _ct);
        _errors["Lake"] = HttpStatusCode.BadRequest;
        await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        _errors.Clear();
        var ui = _services.GetRequiredService<IAppInteraction>();
        var health = Substitute.For<IApiHealthClient>();
        health.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(false, true);
        var network = Substitute.For<IConnectivityService>();
        network.IsInternetAvailable.Returns(true);
        var page = new FishingTripsViewModel(network, ui, new(_trips, new()), _services.GetRequiredService<ISyncOrchestrator>(),
            health, Substitute.For<ILogoutService>(), Substitute.For<ILogoutDialogService>(),
            Substitute.For<IAppNavigator>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<FishingTripsViewModel>.Instance,
            _services.GetRequiredService<TripRefresh>());
        await page.SyncCommand.ExecuteAsync(null);
        await ui.Received(1).DisplayAlertAsync("Sync unavailable", Arg.Any<string>(), "OK");
        page.Retry!.HasProblem.Should().BeTrue();
        _posted.Should().Equal("Lake");
        await page.SyncCommand.ExecuteAsync(null);
        page.Retry.HasProblem.Should().BeFalse();
        _posted.Should().Equal("Lake", "Lake");
        await ui.Received(1).DisplayAlertAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }

    /// <summary>Sign-in failure stops further attempts and leaves both saves intact.</summary>
    [Fact]
    public async Task Expiration_RequiresLoginAndNeverLeaksTheProblemToAnotherAccount()
    {
        _retry.SetAvailable(true);
        await _db.ActivateAsync(_user, _ct);
        _errors["Lake"] = HttpStatusCode.Unauthorized;
        await _trips.AddAsync(new() { IsActive = false, Name = "Lake" }, _ct);
        await _trips.AddAsync(new() { IsActive = false, Name = "River" }, _ct);
        await AdvanceAsync(1);
        _retry.NeedsLogin.Should().BeTrue();
        _retry.Problem.Should().Contain("sign back in");
        _tick.Should().BeNull();
        _posted.Should().Equal("Lake");
        (await _trips.GetDirtyAsync(_ct)).Should().HaveCount(2);
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        _retry.HasProblem.Should().BeFalse();
        await AdvanceAsync(1);
        _posted.Should().Equal("Lake");
        _errors.Clear();
        await _db.ActivateAsync(_user, _ct);
        await AdvanceAsync(1);
        (await _trips.GetDirtyAsync(_ct)).Should().BeEmpty();
    }

    /// <summary>A simultaneous stop cannot hide a known expired session on resume.</summary>
    [Fact]
    public async Task StopDuringUnauthorizedResponse_KeepsRecoveryVisible()
    {
        _api.Configure().CreateAsync(Arg.Any<CreateFishingTripRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _retry.SetAvailable(false);
                return Task.FromException<FishingTripResponse?>(new HttpRequestException(
                    "Expired", null, HttpStatusCode.Unauthorized));
            });
        await _db.ActivateAsync(_user, _ct);
        await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        _retry.SetAvailable(true);
        await AdvanceAsync(1);
        _retry.SetAvailable(true);
        _retry.NeedsLogin.Should().BeTrue();
        _retry.HasProblem.Should().BeTrue();
        _tick.Should().BeNull();
    }

    /// <summary>A disposed timer can still fire. It must not consume a later activation's work.</summary>
    [Fact]
    public async Task PauseAndSwitch_LateCallbacksCannotUpload()
    {
        await _db.ActivateAsync(_user, _ct);
        _retry.SetAvailable(true);
        var paused = _tick!;
        _retry.SetAvailable(false);
        await _trips.AddAsync(new() { Name = "Old" }, _ct);
        paused(null);
        _retry.SetAvailable(true);
        var old = _tick!;
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await _trips.AddAsync(new() { Name = "New" }, _ct);
        old(null);
        await AdvanceAsync(1);
        _posted.Should().Equal("New");
    }

    /// <summary>Edits during a slow request must not queue competing runs or cancel backoff.</summary>
    [Fact]
    public async Task EditBurstDuringUpload_CoalescesAndWaitsForBackoff()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<FishingTripResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Configure().CreateAsync(Arg.Is<CreateFishingTripRequest>(r => r.Name == "First"), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.SetResult();
                return release.Task;
            });
        await _db.ActivateAsync(_user, _ct);
        await _trips.AddAsync(new() { IsActive = false, Name = "First" }, _ct);
        _retry.SetAvailable(true);
        var pending = AdvanceAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await _trips.AddAsync(new() { IsActive = false, Name = "Second" }, _ct);
        await _trips.AddAsync(new() { IsActive = false, Name = "Third" }, _ct);
        _tick.Should().BeNull();
        release.SetException(new HttpRequestException());
        await pending;
        _delay.Should().Be(TimeSpan.FromSeconds(2));
        _posted.Should().BeEmpty();
        (await _trips.GetDirtyAsync(_ct)).Should().HaveCount(3);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _retry.SetAvailable(false);
        await _db.CloseAsync();
        await _services.DisposeAsync();
        Directory.Delete(_root, true);
    }
}
