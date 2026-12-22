using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Catchlogr.Contracts.CatchDTOs;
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

    private FishingTripDetailsViewModel Details(int trip, TimeProvider? clock = null, ITallyStore? store = null)
    {
        var choices = new CustomSpeciesStore(_db);
        var panel = new TallyPanel(store ?? new TallyStore(_db), choices, new(choices, _ui), _ui, Substitute.For<ILogger<TallyPanel>>())
            { Clock = clock ?? TimeProvider.System };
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

    private async Task<(TallyPanel Panel, TaskCompletionSource Write, Task Creation)> PendingPrivateNameAsync()
    {
        var choices = Substitute.For<ICustomSpeciesStore>();
        choices.Scope.Returns(new object());
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        choices.AddAsync(Arg.Any<CustomSpeciesDto>(), Arg.Any<CancellationToken>()).Returns(write.Task);
        var panel = new TallyPanel(Substitute.For<ITallyStore>(), choices, new(choices, _ui), _ui,
            Substitute.For<ILogger<TallyPanel>>());
        panel.Display(new() { Id = 1, IsActive = true }, [], _ => Task.CompletedTask);
        await panel.OpenCommand.ExecuteAsync(null);
        panel.Picker.Query = "Lake fish";
        return (panel, write, panel.Picker.CreatePrivateCommand.ExecuteAsync(null));
    }

    /// <summary>Back and Cancel must leave a newly saved private name selected for confirmation.</summary>
    [Fact]
    public async Task Tally_CancelDuringPrivateSaveKeepsSelectionVisible()
    {
        var (panel, write, creation) = await PendingPrivateNameAsync();
        panel.CancelCommand.Execute(null);
        panel.Picking.Should().BeTrue();
        write.SetResult();
        await creation;
        panel.Picking.Should().BeTrue();
        panel.Picker.Selection.Should().StartWith("Lake fish");
        panel.CancelCommand.Execute(null);
        panel.Picking.Should().BeFalse();
    }

    /// <summary>A delayed failure leaves the name and error available for retry or cancellation.</summary>
    [Fact]
    public async Task Tally_CancelDuringPrivateSaveKeepsFailureVisible()
    {
        var (panel, write, creation) = await PendingPrivateNameAsync();
        panel.CancelCommand.Execute(null);
        panel.Picking.Should().BeTrue();
        write.SetException(new IOException());
        await creation;
        panel.Picking.Should().BeTrue();
        panel.Picker.Query.Should().Be("Lake fish");
        panel.Picker.PrivateError.Should().Contain("Try again");
        panel.CancelCommand.Execute(null);
        panel.Picking.Should().BeFalse();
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

    /// <summary>A redundant minus cannot consume a later fish when the same command is retried.</summary>
    [Fact]
    public async Task Tally_EmptyUndoStaysEmptyOnReplay()
    {
        var account = Guid.NewGuid();
        await _db.ActivateAsync(account, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206199", null);
        var store = new TallyStore(_db);
        await store.SetAsync(_db.Connection, key, true, _ct);
        var undo = new PendingTap(Guid.NewGuid(), null);
        await store.TapAsync(_db.Connection, key, undo, _ct);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        await store.TapAsync(_db.Connection, key, new(Guid.NewGuid(), DateTime.UtcNow), _ct);
        await store.TapAsync(_db.Connection, key, undo, _ct);
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(1);
    }

    private async Task<(int Trip, ITallyStore Store, TaskCompletionSource Release)> DelayedTapsAsync()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        var real = new TallyStore(_db);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206199", null);
        await real.SetAsync(_db.Connection, key, true, _ct);
        var store = Substitute.For<ITallyStore>();
        store.ListAsync(trip, Arg.Any<CancellationToken>()).Returns(_ => real.ListAsync(trip, _ct));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.TapAsync(_db.Connection, key, Arg.Any<PendingTap>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await release.Task.WaitAsync(call.Arg<CancellationToken>());
            await real.TapAsync(call.ArgAt<object>(0), key, call.Arg<PendingTap>(), call.Arg<CancellationToken>());
        });
        return (trip, store, release);
    }

    /// <summary>Minus is touchable before the first addition reaches SQLite.</summary>
    [Fact]
    public async Task Tally_ImmediateUndoDuringBurst()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        var row = panel.Rows.Single();
        var taps = Enumerable.Range(0, 10).Select(_ => panel.PlusCommand.ExecuteAsync(row)).ToList();
        var enabled = row.CanUndo && panel.MinusCommand.CanExecute(row);
        if (enabled) taps.Add(panel.MinusCommand.ExecuteAsync(row));
        release.SetResult();
        await Task.WhenAll(taps);
        enabled.Should().BeTrue();
        row.Quick.Should().Be(9);
        details.CatchesCount.Should().Be(9);
    }

    /// <summary>A delayed save cannot shift capture time or let trip closure overtake a burst.</summary>
    [Fact]
    public async Task Tally_CloseWaitsForQueuedWrites()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var clock = Substitute.For<TimeProvider>();
        var now = DateTimeOffset.UtcNow;
        clock.GetUtcNow().Returns(now);
        var details = Details(trip, clock, store);
        var panel = details.Tallies!;
        await details.OnPageAppearingAsync(_ct);
        var row = panel.Rows.Single();
        var taps = Task.WhenAll(panel.PlusCommand.ExecuteAsync(row), panel.PlusCommand.ExecuteAsync(row));
        clock.GetUtcNow().Returns(now.AddHours(1));
        var end = details.EndUnknownCommand.ExecuteAsync(null);
        end.IsCompleted.Should().BeFalse();
        release.SetResult();
        await Task.WhenAll(taps, end);
        var saved = (await new TallyStore(_db).PendingAsync(_ct)).Single();
        QuickTap.Read(saved.TapHistory).Select(t => t.CaughtAt).Should().Equal(now.UtcDateTime, now.UtcDateTime);
        panel.CanEdit.Should().BeFalse();
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(2);
    }

    /// <summary>End fences new input immediately while preserving the previous tap through cancellation or commit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tally_EndBlocksNewInputWhileDraining(bool cancel)
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        var row = panel.Rows.Single();
        var accepted = panel.PlusCommand.ExecuteAsync(row);
        row.Editor.OpenCommand.Execute(null);
        row.Editor.Quantity = "3";
        var end = cancel ? details.EndTripCommand : details.EndUnknownCommand;
        var closing = end.ExecuteAsync(null);
        var editing = panel.CanEdit;
        await panel.SaveBatchCommand.ExecuteAsync(row);
        var latePlus = panel.PlusCommand.ExecuteAsync(row);
        var lateMinus = panel.MinusCommand.ExecuteAsync(row);
        var ignored = latePlus.IsCompletedSuccessfully && lateMinus.IsCompletedSuccessfully;
        if (cancel)
        {
            end.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing);
        }
        release.SetResult();
        await Task.WhenAll(accepted, latePlus, lateMinus);
        if (!cancel) await closing;
        editing.Should().BeFalse();
        ignored.Should().BeTrue();
        panel.CanEdit.Should().Be(cancel);
        if (cancel)
        {
            await panel.PlusCommand.ExecuteAsync(panel.Rows.Single());
            await end.ExecuteAsync(null);
        }
        panel.CanEdit.Should().BeFalse();
        var saved = (await new TallyStore(_db).PendingAsync(_ct)).Single();
        QuickTap.Read(saved.TapHistory).Should().HaveCount(cancel ? 2 : 1).And.OnlyContain(t => t.CaughtAt != null);
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "");
    }

    /// <summary>A rejected known end restores counting and allows retry with an unknown end.</summary>
    [Fact]
    public async Task Tally_EndValidationFailureRestoresInput()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        await _fish.AddAsync(new() { FishingTripLocalId = trip, Species = "Pike", CaughtAt = DateTime.UtcNow.AddHours(1) }, _ct);
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        var first = panel.PlusCommand.ExecuteAsync(panel.Rows.Single());
        var closing = details.EndTripCommand.ExecuteAsync(null);
        release.SetResult();
        await Task.WhenAll(first, closing);
        await _ui.Received().DisplayAlertAsync("Trip", "Trip times must include all catches.", "OK");
        panel.CanEdit.Should().BeTrue();
        details.CatchesCount.Should().Be(2);
        await panel.PlusCommand.ExecuteAsync(panel.Rows.Single());
        await details.EndUnknownCommand.ExecuteAsync(null);
        panel.CanEdit.Should().BeFalse();
        details.CatchesCount.Should().Be(3);
    }

    /// <summary>System back, History and another details instance share the activation's writes.</summary>
    [Fact]
    public async Task Tally_ReopenWaitsForOriginalBurstBeforeEnding()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var original = Details(trip, store: store);
        await original.OnPageAppearingAsync(_ct);
        var panel = original.Tallies!;
        var row = panel.Rows.Single();
        var taps = Task.WhenAll(panel.PlusCommand.ExecuteAsync(row), panel.PlusCommand.ExecuteAsync(row));
        original.OnPageDisappearing();
        var history = Dashboard();
        var read = history.OnPageAppearingAsync(_ct);
        var reopened = Details(trip, store: store);
        var open = reopened.OnPageAppearingAsync(_ct);
        var close = reopened.EndUnknownCommand.ExecuteAsync(null);
        var timeout = Task.Delay(500, _ct);
        var first = await Task.WhenAny(read, close, timeout);
        release.SetResult();
        await Task.WhenAll(taps, read, open, close);
        first.Should().BeSameAs(timeout);
        history.Trips.Single().CatchCount.Should().Be(2);
        reopened.CatchesCount.Should().Be(2);
        (await _trips.GetByIdAsync(trip, _ct))!.IsActive.Should().BeFalse();
    }

    /// <summary>Closing the old activation cancels its pending writes without blocking the new trip.</summary>
    [Fact]
    public async Task Tally_ReopenAccountSwitchCancelsOldQueue()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var original = Details(trip, store: store);
        await original.OnPageAppearingAsync(_ct);
        var panel = original.Tallies!;
        var row = panel.Rows.Single();
        var taps = Task.WhenAll(panel.PlusCommand.ExecuteAsync(row), panel.PlusCommand.ExecuteAsync(row));
        original.OnPageDisappearing();
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        (await _trips.AddAsync(new() { Name = "Bay" }, _ct)).Should().Be(trip);
        var next = Details(trip);
        await next.OnPageAppearingAsync(_ct);
        await PrepareAsync(next.Tallies!, "gös");
        await next.Tallies!.PlusCommand.ExecuteAsync(next.Tallies.Rows.Single());
        await next.EndUnknownCommand.ExecuteAsync(null);
        var finished = await Task.WhenAny(taps, Task.Delay(500, _ct));
        release.SetResult();
        await taps;
        finished.Should().BeSameAs(taps);
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(1);
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "");
    }

    /// <summary>A failed read after commit offers a read-only retry and keeps exactly one fish.</summary>
    [Fact]
    public async Task Tally_CommittedTapRetriesOnlyRefresh()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        release.SetResult();
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var real = new TallyStore(_db);
        store.ListAsync(trip, Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<List<TallyLocalEntity>>(new IOException("busy")),
            _ => real.ListAsync(trip, _ct));
        _ui.DisplayAlertAsync("Tally", Arg.Any<string>(), "Refresh", "Later").Returns(true);
        var panel = details.Tallies!;
        await panel.PlusCommand.ExecuteAsync(panel.Rows.Single());
        await _ui.Received().DisplayAlertAsync("Tally", Arg.Is<string>(m => m.Contains("saved")
            && !m.Contains("try again")), "Refresh", "Later");
        details.CatchesCount.Should().Be(1);
        QuickTap.Read((await real.PendingAsync(_ct)).Single().TapHistory).Should().ContainSingle();
    }

    /// <summary>Leaving cancels a stale refresh without cancelling the committed write or reporting failure.</summary>
    [Fact]
    public async Task Tally_LeavingDuringRefreshKeepsSavedFish()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        release.SetResult();
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<List<TallyLocalEntity>>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ListAsync(trip, Arg.Any<CancellationToken>()).Returns(call =>
        {
            reading.SetResult(call.Arg<CancellationToken>());
            return result.Task;
        });
        var panel = details.Tallies!;
        var tap = panel.PlusCommand.ExecuteAsync(panel.Rows.Single());
        var refresh = await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        details.OnPageDisappearing();
        refresh.IsCancellationRequested.Should().BeTrue();
        result.SetCanceled(refresh);
        await tap;
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(1);
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "", "");
    }

    /// <summary>A delayed membership snapshot contributes its own fish exactly once before local taps.</summary>
    [Fact]
    public async Task Tally_AdoptRemoteWithoutLosingLocalTaps()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake" }, _ct);
        var parent = Guid.NewGuid();
        await _db.Connection.ExecuteAsync("UPDATE FishingTripLocalEntity SET ServerId = ?", parent.ToString());
        var store = new TallyStore(_db);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206199", null);
        await store.SetAsync(_db.Connection, key, true, _ct);
        var local = new PendingTap(Guid.NewGuid(), DateTime.UtcNow);
        await store.TapAsync(_db.Connection, key, local, _ct);
        var earlier = new QuickTap(Guid.NewGuid(), DateTime.UtcNow);
        var remote = new TallyDto(Guid.NewGuid(), parent, key.SpeciesId, null, 2, false, [earlier]);
        await store.MergeAsync([remote], _ct);
        await store.MergeAsync([remote], _ct);
        var merged = (await store.PendingAsync(_ct)).Single().ToRequest(parent);
        merged.Id.Should().Be(remote.Id);
        merged.Revision.Should().Be(3);
        merged.Taps!.Select(t => t.Id).Should().Equal(earlier.Id, local.Id);
    }

    /// <summary>Trying to reopen a pending group cannot replace its ID before a lost local result.</summary>
    [Fact]
    public async Task Tally_BatchRetryAfterLocalAcknowledgementLoss()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var real = new TallyStore(_db);
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        var row = panel.Rows.Single();
        row.Editor.OpenCommand.Execute(null);
        row.Editor.Quantity = "3";
        await real.SetAsync(_db.Connection, new(trip, "urn:lsid:dyntaxa.se:Taxon:206198", null), true, _ct);
        await details.OnPageAppearingAsync(_ct);
        panel.Rows.Should().HaveCount(2).And.Contain(row);
        var attempts = new List<Guid>();
        store.TapAsync(_db.Connection, Arg.Any<TallyKey>(), Arg.Any<PendingTap>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                attempts.Add(call.Arg<PendingTap>().Id);
                await release.Task.WaitAsync(_ct);
                await real.TapAsync(_db.Connection, call.Arg<TallyKey>(), call.Arg<PendingTap>(), _ct);
                if (attempts.Count == 1) throw new IOException("lost result");
            });
        var save = panel.SaveBatchCommand.ExecuteAsync(row);
        var canReopen = row.Editor.OpenCommand.CanExecute(null);
        var otherAvailable = panel.Rows.Single(r => r != row).Editor.OpenCommand.CanExecute(null);
        row.Editor.OpenCommand.Execute(null);
        var reopened = row.Editor.IsOpen;
        release.SetResult();
        await save;
        row.Editor.IsOpen.Should().BeTrue();
        var restored = row.Editor.Quantity;
        row.Editor.Quantity = "3";
        await panel.SaveBatchCommand.ExecuteAsync(row);
        row.Editor.IsOpen.Should().BeFalse();
        row.Quick.Should().Be(3);
        attempts.Should().Equal(attempts[0], attempts[0]);
        restored.Should().Be("3");
        canReopen.Should().BeFalse();
        reopened.Should().BeFalse();
        otherAvailable.Should().BeTrue();
        row.Editor.OpenCommand.CanExecute(null).Should().BeTrue();
    }

    /// <summary>Grouped input drains before closure, even when submitted twice and immediately corrected.</summary>
    [Fact]
    public async Task Tally_BatchDrainsBeforeEnd()
    {
        var (trip, store, release) = await DelayedTapsAsync();
        var details = Details(trip, store: store);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        var row = panel.Rows.Single();
        row.Editor.OpenCommand.Execute(null);
        row.Editor.Quantity = "3";
        var first = panel.SaveBatchCommand.ExecuteAsync(row);
        var duplicate = panel.SaveBatchCommand.ExecuteAsync(row);
        var enabled = row.CanUndo;
        var minus = panel.MinusCommand.ExecuteAsync(row);
        var end = details.EndUnknownCommand.ExecuteAsync(null);
        release.SetResult();
        await Task.WhenAll(first, duplicate, minus, end);
        enabled.Should().BeTrue();
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(2);
    }

    /// <summary>Mix reported times and check species and history after a real account reopen.</summary>
    [Fact]
    public async Task Tally_MixedAdditionsPreservePhotoAndDetailsAtZero()
    {
        var account = Guid.NewGuid();
        await _db.ActivateAsync(account, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-2) }, _ct);
        var photo = await SeedDetailsAsync(trip);
        var details = Details(trip);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        await PrepareAsync(panel, "gös");
        var row = panel.Rows.Single();
        await panel.PlusCommand.ExecuteAsync(row);
        var day = DateTime.Today.AddDays(-1);
        row.Editor.OpenCommand.Execute(null);
        row.Editor.Quantity = "3";
        row.Editor.Timing = BatchEditor.Interval;
        row.Editor.FromDate = row.Editor.ToDate = day;
        row.Editor.FromTime = "09:15";
        row.Editor.ToTime = "10:30";
        await panel.SaveBatchCommand.ExecuteAsync(row);
        row.Editor.OpenCommand.Execute(null);
        row.Editor.Quantity = "2";
        await panel.SaveBatchCommand.ExecuteAsync(row);
        await panel.MinusCommand.ExecuteAsync(row);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        await details.OnPageAppearingAsync(_ct);
        row = panel.Rows.Single();
        row.Quick.Should().Be(5);
        row.Total.Should().Be(7);
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(9);
        for (var left = 4; left >= 0; left--)
        {
            await panel.MinusCommand.ExecuteAsync(row);
            row.Quick.Should().Be(left);
            details.CatchesCount.Should().Be(left + 4);
        }
        panel.Rows.Single().Total.Should().Be(2);
        (await _fish.GetByIdAsync(photo.Id, _ct)).Should().BeEquivalentTo(photo);
        var saved = (await new TallyStore(_db).ListAsync(trip, _ct)).Single();
        var taps = QuickTap.Read(saved.TapHistory);
        taps[1].Batch.Should().Be(new QuickBatch(3, QuickBatch.Approximate,
            day.AddHours(9.25).ToUniversalTime(), day.AddHours(10.5).ToUniversalTime()));
        taps[2].Batch.Should().Be(new QuickBatch(2, QuickBatch.Unknown));
        taps.Skip(1).Should().OnlyContain(t => t.CaughtAt == null);
        taps.Skip(3).Select(t => t.UndoOf).Should().Equal(taps[2].Id, taps[2].Id,
            taps[1].Id, taps[1].Id, taps[1].Id, taps[0].Id);
    }

    /// <summary>Queued taps retain their own instants, independent of clock order and existing details.</summary>
    [Fact]
    public async Task Tally_BurstSurvivesUpgradeUndoAndOfflineRestart()
    {
        var account = Guid.NewGuid();
        await _db.ActivateAsync(account, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        var photo = await SeedDetailsAsync(trip);
        var clock = Substitute.For<TimeProvider>();
        var details = Details(trip, clock);
        await details.OnPageAppearingAsync(_ct);
        var panel = details.Tallies!;
        await PrepareAsync(panel, "gös");
        await PrepareAsync(panel, "gös", true);
        await _db.Connection.ExecuteAsync("ALTER TABLE TallyLocalEntity DROP COLUMN TapHistory");
        await _db.Connection.ExecuteAsync("ALTER TABLE TallyLocalEntity DROP COLUMN EmptyUndoIds");
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        await details.OnPageAppearingAsync(_ct);
        var fish = panel.Rows.Single(r => r.SpeciesId != null);
        var other = panel.Rows.Single(r => r.CustomSpeciesId != null);
        var now = DateTimeOffset.UtcNow;
        clock.GetUtcNow().Returns(now, now, now, now.AddMinutes(-1));
        await Task.WhenAll(panel.PlusCommand.ExecuteAsync(fish), panel.PlusCommand.ExecuteAsync(other),
            panel.PlusCommand.ExecuteAsync(fish), panel.PlusCommand.ExecuteAsync(fish), panel.MinusCommand.ExecuteAsync(fish));
        fish.Total.Should().Be(4);
        other.Total.Should().Be(1);
        details.CatchesCount.Should().Be(7);
        await panel.RemoveCommand.ExecuteAsync(fish);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(account, _ct);
        var store = new TallyStore(_db);
        var row = (await store.PendingAsync(_ct)).Single(t => t.SpeciesId != null);
        var taps = row.ToRequest(Guid.NewGuid()).Taps!;
        taps.Select(t => t.CaughtAt).Should().Equal(now.UtcDateTime, now.UtcDateTime, now.AddMinutes(-1).UtcDateTime, null);
        taps[3].UndoOf.Should().Be(taps[2].Id);
        taps.Select(t => t.Id).Should().OnlyHaveUniqueItems();
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(7);
        await details.OnPageAppearingAsync(_ct);
        fish = panel.Rows.Single(r => r.SpeciesId != null);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => panel.MinusCommand.ExecuteAsync(fish)));
        fish.Total.Should().Be(2);
        details.CatchesCount.Should().Be(5);
        (await _fish.GetByIdAsync(photo.Id, _ct)).Should().BeEquivalentTo(photo);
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
        => new(network ?? Substitute.For<IConnectivityService>(), _ui, new(_trips, new()),
        sync ?? Substitute.For<ISyncOrchestrator>(), health ?? Substitute.For<IApiHealthClient>(), Substitute.For<ILogoutService>(),
        Substitute.For<ILogoutDialogService>(), _nav, Substitute.For<ILogger<FishingTripsViewModel>>(), refresh: _visible);

    private AddEditCatchViewModel FirstCatch()
    {
        var form = new AddEditCatchViewModel(_ui, _nav, new(_fish, _trips, new CustomSpeciesStore(_db)), Substitute.For<IPhotoCaptureService>());
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["firstCatch"] = "1" });
        form.Species = "Perch";
        return form;
    }

    /// <summary>Only the implicit trip draft should promise to start an outing.</summary>
    [Fact]
    public async Task FirstCatch_TitleDistinguishesNewTripFromExistingTrip()
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        var form = FirstCatch();
        form.Title.Should().Be("First catch of a new trip");
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = "1" });
        form.Title.Should().Be("New Catch");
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
        var start = new AddEditFishingTripViewModel(_ui, _nav, new(_trips), Substitute.For<IDeviceLocationService>(),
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
