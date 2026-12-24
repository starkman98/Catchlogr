using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Exercises reminder delivery against real account databases without wall-clock waits.</summary>
public sealed class TripReminderTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly IAppInteraction _ui = Substitute.For<IAppInteraction>();
    private readonly IAppNavigator _navigator = Substitute.For<IAppNavigator>();
    private readonly ITripAlarm _alarm = Substitute.For<ITripAlarm>();
    private readonly AccountSession _session = new();
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly TripRefresh _visible;
    private readonly TripReminder _reminder;
    private DateTime _now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private TimerCallback? _tick;
    private Action<Action> _dispatch = action => action();

    /// <summary>Capture the foreground timer and dispatch UI work synchronously.</summary>
    public TripReminderTests()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(_ => new DateTimeOffset(_now));
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>())
            .Returns(call =>
            {
                _tick = call.Arg<TimerCallback>();
                return Substitute.For<ITimer>();
            });
        _db = new(new() { RootDirectory = _root.FullName, FileName = "plans.db3" }, _session);
        _trips = new(_db, clock);
        _ui.When(x => x.BeginInvokeOnMainThread(Arg.Any<Action>())).Do(call => _dispatch(call.Arg<Action>()));
        _visible = new(_session);
        _reminder = new(_session, _alarm, clock, new(_ui, _navigator, NullLogger<TripPrompt>.Instance, _visible),
            NullLogger<TripReminder>.Instance);
    }

    private async Task<int> StartAsync(Guid user)
    {
        await _db.ActivateAsync(user, _ct);
        _reminder.Resume();
        var id = await _trips.AddAsync(new() { Name = "Reeds", StartTime = _now, PlannedEndTime = _now.AddHours(1) }, _ct);
        await _reminder.CurrentRun;
        return id;
    }

    /// <summary>A trip commit must replace the alarm before the rest of sync can finish.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TripCommitPrecedesStalledCatchStream(bool close)
    {
        var id = await StartAsync(Guid.NewGuid());
        _reminder.Stop();
        _alarm.ClearReceivedCalls();
        var remote = (await _trips.GetByIdAsync(id, _ct))!;
        remote.IsDirty = false;
        remote.IsActive = !close;
        if (close) remote.EndTime = _now.AddMinutes(30);
        else remote.PlannedEndTime = _now.AddHours(2);
        _now = _now.AddMinutes(59);
        var metadata = new SyncMetadataRepository(_db);
        var trips = Substitute.For<IFishingTripSyncService>();
        trips.SyncAsync(_ct).Returns(_ => metadata.CommitTripsAsync([remote], _now, _ct));
        var catches = Substitute.For<ICatchSyncService>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catches.SyncAsync(_ct).Returns(_ =>
        {
            entered.SetResult();
            return release.Task;
        });
        var sync = new AccountSyncOrchestrator(_session, new SyncOrchestrator(trips, catches,
            NullLogger<SyncOrchestrator>.Instance), _trips, new CatchLocalRepository(_db), new CustomSpeciesStore(_db));
        var pending = sync.RefreshAsync(_ct);
        try
        {
            await Task.WhenAny(entered.Task, pending).WaitAsync(_ct);
            entered.Task.IsCompleted.Should().BeTrue();
            _alarm.Received().Replace(close ? null : remote.PlannedEndTime);
        }
        finally
        {
            release.TrySetResult();
            await pending;
        }
    }

    /// <summary>A stale save cannot replace a committed known end or plan, even after reopening SQLite.</summary>
    [Theory]
    [InlineData("active")]
    [InlineData("unknown")]
    [InlineData("correction")]
    [InlineData("plan")]
    public async Task TripCommitWinsOverStaleSave(string edit)
    {
        var user = Guid.NewGuid();
        var id = await StartAsync(user);
        var stale = (await _trips.GetByIdAsync(id, _ct))!;
        var remote = (await _trips.GetByIdAsync(id, _ct))!;
        _now = _now.AddHours(1);
        remote.IsDirty = false;
        if (edit == "plan") remote.PlannedEndTime = null;
        else
        {
            remote.IsActive = false;
            remote.EndTime = _now;
        }
        await new SyncMetadataRepository(_db).CommitTripsAsync([remote], _now, _ct);
        stale.Note = "Stale";
        if (edit is "unknown" or "correction") stale.IsActive = false;
        if (edit == "correction") stale.EndTime = _now.AddMinutes(-1);
        await Assert.ThrowsAsync<TripValidationException>(() => _trips.UpdateAsync(stale, _ct));
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(user, _ct);
        var persisted = (await _trips.GetByIdAsync(id, _ct))!;
        persisted.EndTime.Should().Be(remote.EndTime);
        persisted.IsActive.Should().Be(remote.IsActive);
        persisted.PlannedEndTime.Should().Be(remote.PlannedEndTime);
        persisted.IsDirty.Should().BeFalse();
    }

    /// <summary>Two inactive copies can still disagree on the actual time.</summary>
    [Fact]
    public async Task EarlierCorrectionCannotReplaceNewerActualEnd()
    {
        var user = Guid.NewGuid();
        var id = await StartAsync(user);
        _now = _now.AddHours(1);
        var closed = (await _trips.GetByIdAsync(id, _ct))!;
        closed.IsActive = false;
        closed.EndTime = _now.AddMinutes(-10);
        await _trips.UpdateAsync(closed, _ct);
        var stale = (await _trips.GetByIdAsync(id, _ct))!;
        var remote = (await _trips.GetByIdAsync(id, _ct))!;
        remote.IsDirty = false;
        remote.EndTime = _now;
        await _trips.SaveFromServerAsync(remote, _ct);
        stale.EndTime = _now.AddMinutes(-5);
        await Assert.ThrowsAsync<TripValidationException>(() => _trips.UpdateAsync(stale, _ct));
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(user, _ct);
        (await _trips.GetByIdAsync(id, _ct))!.EndTime.Should().Be(_now);
    }

    /// <summary>Unavailable permission services cannot block a local save or due prompt.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionFailureLeavesLocalReminderUsable(bool request)
    {
        var device = Substitute.For<INotificationPermission>();
        device.CanRequestAsync(request).Returns<Task<bool>>(_ => throw new PlatformNotSupportedException());
        var permission = new TripAlertPermission(device, NullLogger<TripAlertPermission>.Instance);
        (await permission.CanRequestAsync(request)).Should().BeFalse();
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        _reminder.Resume();
        var start = _now.ToLocalTime();
        var plan = _now.AddMinutes(20).ToLocalTime();
        var editor = new AddEditFishingTripViewModel(_ui, _navigator, new(_trips, _session),
            Substitute.For<IDeviceLocationService>(), Substitute.For<ILocationSearchApiClient>(),
            NullLogger<AddEditFishingTripViewModel>.Instance)
        {
            StartDate = start.Date, StartTimeOfDay = start.TimeOfDay,
            HasPlan = true, PlanDate = plan.Date, PlanTime = plan.TimeOfDay
        };
        await editor.SaveCommand.ExecuteAsync(null);
        var id = (await _trips.GetAllAsync(_ct)).Single().Id;
        await _reminder.CurrentRun;
        _now = _now.AddMinutes(20);
        _tick!(null);
        await _reminder.CurrentRun;
        await _ui.Received(1).DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing");
        (await _trips.GetByIdAsync(id, _ct))!.IsActive.Should().BeTrue();
    }

    /// <summary>A stale timer, removed plan and closed outing cannot prompt.</summary>
    [Fact]
    public async Task RescheduleRemoveAndClose()
    {
        var id = await StartAsync(Guid.NewGuid());
        _alarm.Received().Replace(_now.AddHours(1));
        var stale = _tick!;
        var trip = (await _trips.GetByIdAsync(id, _ct))!;
        trip.PlannedEndTime = _now.AddHours(2);
        await _trips.UpdateAsync(trip, _ct);
        await _reminder.CurrentRun;
        _alarm.Received().Replace(trip.PlannedEndTime);
        _now = _now.AddHours(1);
        stale(null);
        await _reminder.CurrentRun;
        trip.PlannedEndTime = null;
        _alarm.ClearReceivedCalls();
        await _trips.UpdateAsync(trip, _ct);
        await _reminder.CurrentRun;
        _alarm.Received().Replace(null);
        trip.PlannedEndTime = _now.AddHours(1);
        await _trips.UpdateAsync(trip, _ct);
        await _reminder.CurrentRun;
        _alarm.ClearReceivedCalls();
        trip.IsActive = false;
        await _trips.UpdateAsync(trip, _ct);
        await _reminder.CurrentRun;
        _alarm.Received().Replace(null);
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "", "");
    }

    /// <summary>Offline return prompts even without delivery. Dismissal leaves the outing open.</summary>
    [Fact]
    public async Task DueAfterRestart()
    {
        var user = Guid.NewGuid();
        _alarm.When(x => x.Replace(Arg.Any<DateTime?>())).Do(_ => throw new InvalidOperationException());
        var id = await StartAsync(user);
        _reminder.Stop();
        await _db.CloseAsync(_ct);
        _now = _now.AddHours(1);
        await _db.ActivateAsync(user, _ct);
        _reminder.Resume();
        await _reminder.CurrentRun;
        await _ui.Received(1).DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing");
        var trip = (await _trips.GetByIdAsync(id, _ct))!;
        trip.EndTime.Should().BeNull();
        trip.IsActive.Should().BeTrue();
        _now = _now.AddMinutes(10);
        trip.EndTime = _now;
        trip.IsActive = false;
        await _trips.UpdateAsync(trip, _ct);
        await _reminder.CurrentRun;
        (await _trips.GetAllAsync(_ct)).Should().ContainSingle(t =>
            t.EndTime == _now && t.PlannedEndTime == _now.AddMinutes(-10) && t.IsActive == false);
    }

    /// <summary>A queued prompt and a stale timer cannot reach another account with the same local ID.</summary>
    [Fact]
    public async Task SwitchWhilePromptQueued()
    {
        Action? queued = null;
        _dispatch = action => queued = action;
        var user = Guid.NewGuid();
        var id = await StartAsync(user);
        var stale = _tick!;
        _now = _now.AddHours(1);
        stale(null);
        await _reminder.CurrentRun;
        queued.Should().NotBeNull();
        _alarm.ClearReceivedCalls();
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        _alarm.Received().Replace(null);
        _reminder.Resume();
        var otherId = await _trips.AddAsync(new() { StartTime = _now, PlannedEndTime = _now.AddHours(2) }, _ct);
        otherId.Should().Be(id);
        await _reminder.CurrentRun;
        _alarm.Received().Replace(_now.AddHours(2));
        _alarm.ClearReceivedCalls();
        stale(null);
        queued!();
        await _reminder.CurrentRun;
        _alarm.DidNotReceiveWithAnyArgs().Replace(null);
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "", "");
    }

    /// <summary>Accepting a due reminder leads to explicit end choices without writing an end.</summary>
    [Fact]
    public async Task ForegroundTimerOpensEndChoicesOnlyOnce()
    {
        _ui.DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing").Returns(true);
        var id = await StartAsync(Guid.NewGuid());
        _now = _now.AddHours(1);
        _tick!(null);
        await _reminder.CurrentRun;
        _reminder.Resume();
        await _reminder.CurrentRun;
        await _navigator.Received(1).GoToAsync($"FishingTripDetailsPage?tripLocalId={id}", Arg.Any<CancellationToken>());
        (await _trips.GetByIdAsync(id, _ct))!.EndTime.Should().BeNull();
    }

    /// <summary>Accepting a due prompt on the resumed outing must not stack another details page.</summary>
    [Fact]
    public async Task PromptOnResumedOutingKeepsExistingDetails()
    {
        _ui.DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing").Returns(true);
        var id = await StartAsync(Guid.NewGuid());
        _visible.Show(id, _ => Task.CompletedTask);
        _now = _now.AddHours(1);
        _tick!(null);
        await _reminder.CurrentRun;
        await _ui.Received(1).DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing");
        await _navigator.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        (await _trips.GetByIdAsync(id, _ct))!.IsActive.Should().BeTrue();
    }

    /// <summary>A pending dialog survives a pause but loses authority on logout.</summary>
    [Fact]
    public async Task OpenDialogCannotActAfterSwitch()
    {
        var answer = new TaskCompletionSource<bool>();
        _ui.DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing").Returns(answer.Task);
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        _reminder.Resume();
        await _trips.AddAsync(new() { StartTime = _now.AddHours(-1), PlannedEndTime = _now }, _ct);
        await _reminder.CurrentRun;
        _reminder.Stop();
        _reminder.Resume();
        await _reminder.CurrentRun;
        await _ui.Received(1).DisplayAlertAsync("Planned end", Arg.Any<string>(), "End trip", "Keep fishing");
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        answer.SetResult(true);
        await _navigator.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync(_ct);
        _root.Delete(true);
    }
}
