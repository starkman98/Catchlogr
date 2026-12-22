using System.Net;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Entities;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Exercise conversion through the editor and SQLite transactions.</summary>
public sealed class CountedFishTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly Guid _user = Guid.NewGuid();
    private readonly AccountSession _session = new();
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly CatchLocalRepository _catches;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static readonly DateTime Exact = new DateTime(2025, 10, 26, 0, 30, 42, DateTimeKind.Utc).AddTicks(1234567);

    /// <summary>Use the actual account database and repositories.</summary>
    public CountedFishTests()
    {
        _db = new(new() { RootDirectory = _root.FullName }, _session);
        _trips = new(_db);
        _catches = new(_db);
    }

    private async Task RestartAsync()
    {
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync();
        _root.Delete(true);
    }

    /// <summary>Open a selected addition through the same query forwarded by Shell.</summary>
    [Theory]
    [InlineData("Exact")]
    [InlineData("Unknown")]
    [InlineData("Approximate")]
    public async Task DetailFormPreservesPrecisionAcrossRestart(string precision)
    {
        await _db.ActivateAsync(_user, _ct);
        _zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = Exact.AddHours(-1) }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206139", null);
        var store = new TallyStore(_db);
        await store.SetAsync(_db.Connection, key, true, _ct);
        var source = Guid.NewGuid();
        QuickBatch? batch = precision switch
        {
            "Exact" => null,
            "Unknown" => new(3, precision),
            _ => new(3, precision, Exact.AddMinutes(-8), Exact)
        };
        DateTime? instant = batch is null ? Exact : null;
        await store.TapAsync(_db.Connection, key, new(source, instant, batch), _ct);
        var tally = (await store.ListAsync(trip, _ct)).Single();
        var form = await OpenAsync(store, trip, tally.ClientCreateId!.Value, source);
        if (instant.HasValue)
        {
            form.CaughtTimeOfDay.Hours.Should().Be(2);
            form.CaughtTimeOfDay = new TimeSpan(2, 30, 0);
        }
        form.Note = "Bank";
        var queue = _session.Active!.Taps;
        queue.TryStopInput(trip).Should().BeTrue();
        await form.SaveCommand.ExecuteAsync(null);
        (await _catches.GetAllAsync(_ct)).Should().BeEmpty();
        queue.ResumeInput(trip);
        await form.SaveCommand.ExecuteAsync(null);
        await form.SaveCommand.ExecuteAsync(null);
        await RestartAsync();
        var saved = (await _catches.GetAllAsync(_ct)).Should().ContainSingle().Which;
        saved.SpeciesId.Should().Be(key.SpeciesId);
        saved.Note.Should().Be("Bank");
        var edit = NewForm(store);
        edit.ApplyQueryAttributes(new Dictionary<string, object> { ["catchLocalId"] = saved.Id });
        await WaitForLoadAsync(edit);
        edit.Note = "Updated";
        await edit.SaveCommand.ExecuteAsync(null);
        saved = (await _catches.GetAllAsync(_ct)).Single();
        saved.Note.Should().Be("Updated");
        saved.CaughtAt.Should().Be(instant);
        CatchTiming.Read(saved.TimingJson).Should().Be(CatchTiming.From(batch));
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(batch?.Quantity ?? 1);
    }

    /// <summary>A failed second write rolls the inserted detail back. Retrying consumes only one unit.</summary>
    [Fact]
    public async Task DetailRollbackAndUnavailableUnit()
    {
        await _db.ActivateAsync(_user, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = Exact.AddHours(-1) }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206139", null);
        var store = new TallyStore(_db);
        var db = _db.Connection;
        await store.SetAsync(db, key, true, _ct);
        var source = Guid.NewGuid();
        await store.TapAsync(db, key, new(source, null, new(1, QuickBatch.Unknown)), _ct);
        var fish = new CatchLocalEntity
        {
            ClientCreateId = Guid.NewGuid(), FishingTripLocalId = trip, Species = "Pike", SpeciesId = key.SpeciesId,
            DetailOf = source, CaughtAt = Exact, LocalPhotoPath = "bank.jpg", IsPhotoUploadPending = true
        };
        await Assert.ThrowsAsync<TripValidationException>(() => store.AttachAsync(new object(), key, fish, _ct));
        await db.ExecuteAsync("CREATE TRIGGER reject BEFORE UPDATE ON TallyLocalEntity BEGIN SELECT RAISE(ABORT,'full'); END");
        await Assert.ThrowsAsync<IOException>(() => store.AttachAsync(db, key, fish, _ct));
        (await _catches.GetAllAsync(_ct)).Should().BeEmpty();
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(1);
        await db.ExecuteAsync("DROP TRIGGER reject");
        await store.AttachAsync(db, key, fish, _ct);
        fish.ClientCreateId = Guid.NewGuid();
        await Assert.ThrowsAsync<TripValidationException>(() => store.AttachAsync(db, key, fish, _ct));
        await store.TapAsync(db, key, new(Guid.NewGuid(), null), _ct);
        await store.SetAsync(db, key, false, _ct);
        await RestartAsync();
        var saved = (await _catches.GetAllAsync(_ct)).Single();
        saved.CaughtAt.Should().Be(Exact);
        saved.LocalPhotoPath.Should().Be("bank.jpg");
        saved.IsPhotoUploadPending.Should().BeTrue();
        (await _trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(1);
    }

    private async Task<AddEditCatchViewModel> OpenAsync(TallyStore store, int trip, Guid tally, Guid source)
    {
        var form = NewForm(store);
        form.ApplyQueryAttributes(new Dictionary<string, object>
        {
            ["tripLocalId"] = trip, ["tally"] = tally.ToString(), ["source"] = source.ToString()
        });
        await WaitForLoadAsync(form);
        return form;
    }

    private TimeZoneInfo _zone = TimeZoneInfo.Local;

    private AddEditCatchViewModel NewForm(ITallyStore store)
    {
        var choices = new CustomSpeciesStore(_db);
        return new(_ui, Substitute.For<IAppNavigator>(),
            new(_catches, _trips, choices) { Counted = new(store, new(_session), choices) },
            Substitute.For<IPhotoCaptureService>()) { DeviceZone = _zone };
    }

    private readonly IAppInteraction _ui = Substitute.For<IAppInteraction>();

    private async Task WaitForLoadAsync(AddEditCatchViewModel form)
    {
        await form.Picker.RefreshCommand.ExecutionTask!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (form.IsBusy) await Task.Delay(10, timeout.Token);
    }

    /// <summary>Cancel leaves the group intact. An explicit refinement changes only the selected fish.</summary>
    [Fact]
    public async Task CancelThenRefine()
    {
        await _db.ActivateAsync(_user, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = Exact.AddHours(-1) }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206139", null);
        var store = new TallyStore(_db);
        await store.SetAsync(_db.Connection, key, true, _ct);
        var source = Guid.NewGuid();
        await store.TapAsync(_db.Connection, key, new(source, null, new(2, QuickBatch.Unknown)), _ct);
        var row = (await store.ListAsync(trip, _ct)).Single();
        var tally = row.ClientCreateId!.Value;
        var cancelled = await OpenAsync(store, trip, tally, source);
        await cancelled.CancelCommand.ExecuteAsync(null);
        (await _catches.GetAllAsync(_ct)).Should().BeEmpty();
        (await store.ListAsync(trip, _ct)).Single().TapHistory.Should().Be(row.TapHistory);
        var form = await OpenAsync(store, trip, tally, source);
        form.ExactTime.Should().BeFalse();
        form.ExactTime = true;
        var local = Exact.AddHours(8).ToLocalTime();
        form.CaughtDate = local.Date;
        form.CaughtTimeOfDay = local.TimeOfDay;
        await form.SaveCommand.ExecuteAsync(null);
        var saved = (await _catches.GetAllAsync(_ct)).Single();
        saved.CaughtAt.Should().Be(local.ToUniversalTime());
        saved.TimingJson.Should().BeNull();
        var remaining = (await store.ListAsync(trip, _ct)).Single();
        Application.Services.QuickFish.Remaining(QuickTap.Read(remaining.TapHistory)).Single()
            .Batch.Should().Be(new QuickBatch(1, QuickBatch.Unknown));
    }

    /// <summary>Stockholm skips 02:30 in March and repeats it in October. Neither choice is an instant.</summary>
    [Theory]
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public async Task ClockChangeDoesNotConsumeOrRefine(int month, int day)
    {
        await _db.ActivateAsync(_user, _ct);
        _zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");
        var date = new DateTime(2026, month, day, 0, 0, 0, DateTimeKind.Local);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = Exact.AddDays(-1) }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206139", null);
        var store = new TallyStore(_db);
        await store.SetAsync(_db.Connection, key, true, _ct);
        var source = Guid.NewGuid();
        await store.TapAsync(_db.Connection, key, new(source, null, new(2, QuickBatch.Unknown)), _ct);
        var row = (await store.ListAsync(trip, _ct)).Single();
        var form = await OpenAsync(store, trip, row.ClientCreateId!.Value, source);
        await RefineAsync(form, date);
        (await _catches.GetAllAsync(_ct)).Should().BeEmpty();
        (await store.ListAsync(trip, _ct)).Single().TapHistory.Should().Be(row.TapHistory);
        form.ExactTime = false;
        await form.SaveCommand.ExecuteAsync(null);
        var saved = (await _catches.GetAllAsync(_ct)).Single();
        var edit = NewForm(store);
        edit.ApplyQueryAttributes(new Dictionary<string, object> { ["catchLocalId"] = saved.Id });
        await WaitForLoadAsync(edit);
        await RefineAsync(edit, date);
        var unchanged = (await _catches.GetByIdAsync(saved.Id, _ct))!;
        unchanged.CaughtAt.Should().BeNull();
        unchanged.TimingJson.Should().Be(saved.TimingJson);
        await _ui.Received(2).DisplayAlertAsync("Validation", Arg.Is<string>(s => s.Contains("clock change")), "OK");
    }

    private static Task RefineAsync(AddEditCatchViewModel form, DateTime day)
    {
        form.ExactTime = true;
        form.CaughtDate = day;
        form.CaughtTimeOfDay = new TimeSpan(2, 30, 0);
        return form.SaveCommand.ExecuteAsync(null);
    }

    /// <summary>Superseding a source query cancels the repository read before loading another draft.</summary>
    [Fact]
    public async Task SupersededSourceCancelsRead()
    {
        await _db.ActivateAsync(_user, _ct);
        var store = Substitute.For<ITallyStore>();
        var pending = new TaskCompletionSource<List<TallyLocalEntity>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken read = default;
        store.ListAsync(7, Arg.Any<CancellationToken>()).Returns(call =>
        {
            read = call.Arg<CancellationToken>();
            return pending.Task.WaitAsync(read);
        });
        var form = NewForm(store);
        form.ApplyQueryAttributes(new Dictionary<string, object>
        {
            ["tripLocalId"] = 7, ["tally"] = Guid.NewGuid(), ["source"] = Guid.NewGuid()
        });
        form.IsBusy.Should().BeTrue();
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 8 });
        pending.SetResult([]);
        read.IsCancellationRequested.Should().BeTrue();
        form.IsBusy.Should().BeFalse();
        form.CanSave.Should().BeTrue();
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "");
    }

    /// <summary>Only a first empty acknowledgement can release a rejected first conversion.</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.Conflict, true)]
    public async Task EmptyMembershipConfirmsOnce(HttpStatusCode rejection, bool known)
    {
        await _db.ActivateAsync(_user, _ct);
        var parent = Guid.NewGuid();
        var trip = await _trips.AddAsync(new() { Name = "Lake", ServerId = parent.ToString(), StartTime = Exact }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206139", null);
        var store = new TallyStore(_db);
        var db = _db.Connection;
        await store.SetAsync(db, key, true, _ct);
        var empty = (await store.PendingAsync(_ct)).Single().ToRequest(parent);
        if (known) await store.MergeAsync([empty], _ct);
        var source = Guid.NewGuid();
        await store.TapAsync(db, key, new(source, Exact), _ct);
        await store.AttachAsync(db, key, new()
        {
            ClientCreateId = Guid.NewGuid(), FishingTripLocalId = trip, Species = "Pike", SpeciesId = key.SpeciesId,
            DetailOf = source, CaughtAt = Exact
        }, _ct);
        var local = (await store.PendingAsync(_ct)).Single();
        var policy = new AccountUploadPolicy(_session);
        var error = new HttpRequestException("Create lost race", null, rejection);
        policy.RecordFailure(local, error);
        policy.IsRejected(local).Should().BeTrue();
        await store.MergeAsync([empty with { Revision = 0 }], _ct);
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(local);
        var snapshot = rejection == HttpStatusCode.NotFound ? empty with { Taps = null } : empty;
        await store.MergeAsync([snapshot], _ct);
        var retry = (await store.PendingAsync(_ct)).Single();
        policy.IsRejected(retry).Should().Be(known);
        retry.LocalRevision.Should().Be(known ? local.LocalRevision : local.LocalRevision + 1);
        retry.ServerId.Should().Be(empty.Id.ToString());
        retry.PendingDetails.Should().Be(local.PendingDetails);
        retry.TapHistory.Should().Be(local.TapHistory);
        policy.RecordFailure(retry, error);
        await store.MergeAsync([empty], _ct);
        policy.IsRejected((await store.PendingAsync(_ct)).Single()).Should().BeTrue();
        await RestartAsync();
        await store.MergeAsync([empty with { Taps = null }, empty], _ct);
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(retry);
        var changed = () => store.MergeAsync([empty with { Id = Guid.NewGuid() }], _ct);
        await changed.Should().ThrowAsync<InvalidDataException>();
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(retry);
    }

    /// <summary>A matching marker alone must not override a different addition or competing revision.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyOlderMatchingPrefixRetiresDraftsOnce(bool alreadySynced)
    {
        await _db.ActivateAsync(_user, _ct);
        var parent = Guid.NewGuid();
        var trip = await _trips.AddAsync(new() { Name = "Lake", ServerId = parent.ToString(), StartTime = Exact }, _ct);
        var key = new TallyKey(trip, "urn:lsid:dyntaxa.se:Taxon:206139", null);
        var store = new TallyStore(_db);
        var db = _db.Connection;
        await store.SetAsync(db, key, true, _ct);
        var source = Guid.NewGuid();
        await store.TapAsync(db, key, new(source, Exact), _ct);
        var quick = (await store.PendingAsync(_ct)).Single().ToRequest(parent);
        if (alreadySynced) await store.MergeAsync([quick], _ct);
        await store.AttachAsync(db, key, new()
        {
            ClientCreateId = Guid.NewGuid(), FishingTripLocalId = trip, Species = "Pike", SpeciesId = key.SpeciesId,
            DetailOf = source, CaughtAt = Exact, LocalPhotoPath = "bank.jpg", IsPhotoUploadPending = true
        }, _ct);
        var first = (await store.PendingAsync(_ct)).Single().ToRequest(parent);
        await store.TapAsync(db, key, new(Guid.NewGuid(), Exact), _ct);
        var local = (await store.PendingAsync(_ct)).Single();
        if (!alreadySynced)
            await db.ExecuteAsync("ALTER TABLE TallyLocalEntity DROP COLUMN ConfirmedTapCount");
        await db.ExecuteAsync("ALTER TABLE TallyLocalEntity DROP COLUMN ConfirmedRevision");
        local.ConfirmedRevision = null;
        await RestartAsync();
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(local);
        var taps = first.Taps!;
        var divergent = first with { Taps = [taps[0] with { CaughtAt = Exact.AddSeconds(1) }, taps[1]] };
        var competing = first with { Revision = local.LocalRevision!.Value };
        await store.MergeAsync([divergent, competing, competing with { Revision = competing.Revision + 1 }], _ct);
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(local);
        await store.MergeAsync([quick], _ct);
        await RestartAsync();
        await store.MergeAsync([quick], _ct);
        var pending = (await store.PendingAsync(_ct)).Single();
        pending.LocalRevision.Should().Be(alreadySynced ? local.LocalRevision : local.LocalRevision + 1);
        pending.ConfirmedRevision.Should().Be(quick.Revision);
        pending.PendingDetails.Should().Be(local.PendingDetails);
        pending.TapHistory.Should().Be(local.TapHistory);
        await store.MergeAsync([divergent, first with { Taps = [] }], _ct);
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(pending);
        await store.MergeAsync([first, first, quick], _ct);
        var retry = (await store.PendingAsync(_ct)).Single();
        retry.LocalRevision.Should().Be(pending.LocalRevision + 1);
        retry.TapHistory.Should().Be(local.TapHistory);
        retry.Drafts().Should().BeEmpty();
        var fish = (await _catches.GetDirtyAsync(_ct)).Single();
        fish.IsPhotoUploadPending.Should().BeTrue();
        fish.LocalPhotoPath.Should().Be("bank.jpg");
    }
}
