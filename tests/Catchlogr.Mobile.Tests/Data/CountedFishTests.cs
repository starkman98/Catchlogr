using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Entities;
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
        var form = new AddEditCatchViewModel(Substitute.For<IAppInteraction>(), Substitute.For<IAppNavigator>(),
            new(_catches, _trips, new CustomSpeciesStore(_db)) { Counted = new(store, new(_session), new CustomSpeciesStore(_db)) }, Substitute.For<IPhotoCaptureService>());
        form.ApplyQueryAttributes(new Dictionary<string, object>
        {
            ["tripLocalId"] = trip, ["tally"] = tally.ToString(), ["source"] = source.ToString()
        });
        await form.Picker.RefreshCommand.ExecutionTask!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (form.IsBusy) await Task.Delay(10, timeout.Token);
        return form;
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
}
