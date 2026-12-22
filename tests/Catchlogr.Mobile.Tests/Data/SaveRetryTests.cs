using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Mobile.Core;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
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
        _services = new ServiceCollection()
            .AddMobileCore(new() { Database = new() { RootDirectory = _root } }, new("https://example.test"))
            .AddSingleton(clock).AddSingleton(ui).AddSingleton(_api).AddSingleton(catches)
            .AddSingleton(Substitute.For<IPhotoApiClient>()).BuildServiceProvider();
        _retry = _services.GetRequiredService<SaveRetry>();
        _db = _services.GetRequiredService<ILocalDatabase>();
        _trips = _services.GetRequiredService<IFishingTripLocalRepository>();
    }

    private FishingTripResponse Create(CreateFishingTripRequest trip)
    {
        _posted.Add(trip.Name);
        if (_errors.TryGetValue(trip.Name, out var status))
            throw new HttpRequestException("Injected failure", null, status);
        var now = DateTime.UtcNow;
        return new(Guid.NewGuid(), trip.Name, null, null, null, null, null, now, now, null,
            now, now, null, null, null, null, null, null, null, null, trip.ClientCreateId);
    }

    private async Task AdvanceAsync(int seconds)
    {
        _delay.Should().Be(TimeSpan.FromSeconds(seconds));
        var tick = Interlocked.Exchange(ref _tick, null);
        tick.Should().NotBeNull();
        tick!(null);
        await _retry.CurrentRun.WaitAsync(_ct);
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
            await _trips.AddAsync(new() { Name = name }, _ct);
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
        var key = await local.AddAsync(new() { FishingTripLocalId = parent, Species = "Invalid" }, _ct);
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

    /// <summary>Sign-in failure stops further attempts and leaves both saves intact.</summary>
    [Fact]
    public async Task Expiration_RequiresLoginAndNeverLeaksTheProblemToAnotherAccount()
    {
        _retry.SetAvailable(true);
        await _db.ActivateAsync(_user, _ct);
        _errors["Lake"] = HttpStatusCode.Unauthorized;
        await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        await _trips.AddAsync(new() { Name = "River" }, _ct);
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
        await _trips.AddAsync(new() { Name = "First" }, _ct);
        _retry.SetAvailable(true);
        var pending = AdvanceAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await _trips.AddAsync(new() { Name = "Second" }, _ct);
        await _trips.AddAsync(new() { Name = "Third" }, _ct);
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
