using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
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
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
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
        var session = new AccountSession();
        _db = new(new() { RootDirectory = _root.FullName, FileName = "plans.db3" }, session);
        _trips = new(_db, clock);
        _ui.When(x => x.BeginInvokeOnMainThread(Arg.Any<Action>())).Do(call => _dispatch(call.Arg<Action>()));
        _reminder = new(session, _alarm, clock, new(_ui, _navigator, NullLogger<TripPrompt>.Instance),
            NullLogger<TripReminder>.Instance);
    }

    /// <summary>A stale timer, removed plan and closed outing cannot prompt.</summary>
    [Fact]
    public async Task RescheduleRemoveAndClose()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        _reminder.Resume();
        var id = await _trips.AddAsync(new() { StartTime = _now, PlannedEndTime = _now.AddHours(1) }, _ct);
        await _reminder.CurrentRun;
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
        await _db.ActivateAsync(user, _ct);
        _reminder.Resume();
        var id = await _trips.AddAsync(new() { StartTime = _now, PlannedEndTime = _now.AddHours(1) }, _ct);
        await _reminder.CurrentRun;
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
        await _db.ActivateAsync(user, _ct);
        _reminder.Resume();
        var id = await _trips.AddAsync(new() { StartTime = _now, PlannedEndTime = _now.AddHours(1) }, _ct);
        await _reminder.CurrentRun;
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
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        _reminder.Resume();
        var id = await _trips.AddAsync(new() { StartTime = _now, PlannedEndTime = _now.AddHours(1) }, _ct);
        await _reminder.CurrentRun;
        _now = _now.AddHours(1);
        _tick!(null);
        await _reminder.CurrentRun;
        _reminder.Resume();
        await _reminder.CurrentRun;
        await _navigator.Received(1).GoToAsync($"FishingTripDetailsPage?tripLocalId={id}", Arg.Any<CancellationToken>());
        (await _trips.GetByIdAsync(id, _ct))!.EndTime.Should().BeNull();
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
