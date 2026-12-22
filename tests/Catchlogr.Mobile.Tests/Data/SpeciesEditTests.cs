using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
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

/// <summary>Exercise the catch form across physical SQLite restarts.</summary>
public sealed class SpeciesEditTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly Guid _user = Guid.NewGuid();
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly CatchLocalRepository _catches;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static readonly DateTime Exact = new DateTime(2025, 10, 26, 0, 30, 42, DateTimeKind.Utc).AddTicks(1234567);
    private const string Legacy = "  löja  ";

    /// <summary>Use the actual account database and repositories.</summary>
    public SpeciesEditTests()
    {
        _db = new(new() { RootDirectory = _root.FullName });
        _trips = new(_db);
        _catches = new(_db);
    }

    private async Task<int> SeedAsync()
    {
        await _db.ActivateAsync(_user, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = Exact.AddHours(-1) }, _ct);
        return await _catches.AddAsync(new()
        {
            FishingTripLocalId = trip, Species = Legacy, CaughtAt = Exact,
            LocalPhotoPath = "fish.jpg", IsPhotoUploadPending = true
        }, _ct);
    }

    private async Task<AddEditCatchViewModel> EditAsync(int id)
    {
        var form = new AddEditCatchViewModel(Substitute.For<IAppInteraction>(), Substitute.For<IAppNavigator>(),
            new(_catches, _trips, new CustomSpeciesStore(_db)), Substitute.For<IPhotoCaptureService>());
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        form.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(form.IsEditMode))
                loaded.TrySetResult();
        };
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["catchLocalId"] = id });
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        return form;
    }

    /// <summary>Even same-name private entries are distinguishable without promoting the text.</summary>
    [Fact]
    public async Task PrivateChoice_DistinguishesDuplicatesAndPreservesLegacyOnCorrection()
    {
        var id = await SeedAsync();
        var form = await EditAsync(id);
        await form.Picker.RefreshCommand.ExecutionTask!;
        var picker = form.Picker;
        foreach (var invalid in new[] { "   ", "123 ..", "a\u200bb", new string('a', 101) })
        {
            picker.Query = invalid;
            await picker.CreatePrivateCommand.ExecuteAsync(null);
            picker.PrivateError.Should().NotBeNull();
            picker.CustomSpeciesId.Should().BeNull();
        }
        picker.Query = "  löja  ";
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        var first = picker.CustomSpeciesId;
        picker.Query = "löja";
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        picker.Query = "LÖJA";
        picker.PrivateResults.Select(c => c.Description).Should().HaveCount(2).And.OnlyHaveUniqueItems();
        picker.Results.Should().NotBeEmpty();
        picker.SelectPrivateCommand.Execute(picker.PrivateResults.Single(c => c.Entry.Id == first));
        await form.SaveCommand.ExecuteAsync(null);
        await RestartAsync();
        var saved = (await _catches.GetByIdAsync(id, _ct))!;
        saved.CustomSpeciesId.Should().Be(first);
        saved.SpeciesId.Should().BeNull();
        saved.OriginalSpecies.Should().Be(Legacy);
        var reopened = await EditAsync(id);
        reopened.Picker.Query = "benlöja";
        reopened.Picker.SelectCommand.Execute(reopened.Picker.Results.First());
        await reopened.SaveCommand.ExecuteAsync(null);
        var corrected = (await _catches.GetByIdAsync(id, _ct))!;
        corrected.CustomSpeciesId.Should().BeNull();
        corrected.SpeciesId.Should().EndWith(":206120");
        corrected.OriginalSpecies.Should().Be(Legacy);
        corrected.CaughtAt.Should().Be(Exact);
    }

    /// <summary>Invisible letters cannot create choices, alone or with punctuation.</summary>
    [Fact]
    public async Task PrivateName_RequiresVisibleLettersOffline()
    {
        await _db.ActivateAsync(_user, _ct);
        var store = new CustomSpeciesStore(_db);
        var picker = new SpeciesPickerViewModel(store);
        await picker.RefreshCommand.ExecuteAsync(null);
        foreach (var name in new[] { "\u3164", "-\uffa0!", "\u115f\u1160" })
        {
            picker.Query = name;
            await picker.CreatePrivateCommand.ExecuteAsync(null);
            picker.PrivateError.Should().NotBeNull();
            picker.CustomSpeciesId.Should().BeNull();
        }
        (await store.ListAsync(_ct)).Should().BeEmpty();
        foreach (var name in new[] { "Gädda", "魚" })
        {
            picker.Query = name;
            await picker.CreatePrivateCommand.ExecuteAsync(null);
            picker.Selection.Should().Contain(name);
        }
        (await store.PendingAsync(_ct)).Select(c => c.Name).Should().BeEquivalentTo("Gädda", "魚");
    }

    /// <summary>Requested cancellation must reach callers without showing a storage error.</summary>
    [Fact]
    public async Task PrivateName_CancelledRefreshAndCreatePropagate()
    {
        var store = Substitute.For<ICustomSpeciesStore>();
        store.Scope.Returns(new object());
        var picker = new SpeciesPickerViewModel(store);
        store.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        await picker.RefreshCommand.ExecuteAsync(null);
        picker.Query = "Fish";
        store.AddAsync(Arg.Any<CustomSpeciesDto>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()));
        var add = picker.CreatePrivateCommand.ExecuteAsync(null);
        picker.CreatePrivateCommand.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => add);
        picker.PrivateError.Should().BeNull();
        store.ListAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return new List<CustomSpeciesDto>();
        });
        var read = picker.RefreshCommand.ExecuteAsync(null);
        picker.RefreshCommand.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        picker.PrivateError.Should().BeNull();
    }

    /// <summary>Stale pickers cannot create or attach entries in another account or backend.</summary>
    [Fact]
    public async Task PrivateChoice_UsesActiveAccountAndBackend()
    {
        await _db.ActivateAsync(_user, _ct);
        var store = new CustomSpeciesStore(_db);
        var picker = new SpeciesPickerViewModel(store);
        await picker.RefreshCommand.ExecuteAsync(null);
        picker.Query = "Test fish";
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        var id = picker.CustomSpeciesId;
        picker.Query = "Test fish";
        picker.PrivateResults.Should().ContainSingle();
        picker.Selection.Should().Contain("Test fish");
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        picker.Query.Should().BeEmpty();
        picker.Selection.Should().BeNull();
        picker.CustomSpeciesId.Should().BeNull();
        picker.PrivateResults.Should().BeEmpty();
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        (await store.ListAsync(_ct)).Should().BeEmpty();
        var trip = await _trips.AddAsync(new() { Name = "Lake", StartTime = Exact }, _ct);
        var attach = () => _catches.AddAsync(new()
            { FishingTripLocalId = trip, CaughtAt = Exact, Species = "Test fish", CustomSpeciesId = id }, _ct);
        await attach.Should().ThrowAsync<TripValidationException>();

        var other = new LocalDatabase(new() { RootDirectory = _root.FullName, FileName = "other.db3" });
        try
        {
            await other.ActivateAsync(_user, _ct);
            (await new CustomSpeciesStore(other).ListAsync(_ct)).Should().BeEmpty();
        }
        finally { await other.CloseAsync(_ct); }
        await RestartAsync();
        (await store.PendingAsync(_ct)).Should().ContainSingle().Which.Id.Should().Be(id!.Value);
    }

    /// <summary>Minute-only pickers must not round an unrelated edit or normalize ambiguous text.</summary>
    [Fact]
    public async Task NoteEdit_RetainsExactLegacyValues()
    {
        var id = await SeedAsync();
        var form = await EditAsync(id);
        form.CaughtTimeOfDay = new TimeSpan(form.CaughtTimeOfDay.Hours, form.CaughtTimeOfDay.Minutes, 0);
        form.Note = "Keep";
        await form.SaveCommand.ExecuteAsync(null);
        var saved = (await _catches.GetByIdAsync(id, _ct))!;
        saved.Note.Should().Be("Keep");
        saved.Species.Should().Be(Legacy);
        saved.CaughtAt.Should().Be(Exact);
    }

    private async Task RestartAsync()
    {
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(_user, _ct);
    }

    /// <summary>Upgrading an account must leave the dirty catch unassigned until explicit identification.</summary>
    [Fact]
    public async Task UpgradeAndIdentify_AmbiguousTextSurvivesRestart()
    {
        var id = await SeedAsync();
        var before = (await _catches.GetByIdAsync(id, _ct))!;
        var metadata = new SyncMetadataRepository(_db);
        await metadata.CommitCatchesAsync([], Exact, _ct);
        await _db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN CustomSpeciesId");
        await _db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN SpeciesId");
        await _db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN OriginalSpecies");
        await RestartAsync();
        var upgraded = (await _catches.GetByIdAsync(id, _ct))!;
        upgraded.Should().BeEquivalentTo(before);
        (await metadata.GetLastSyncAsync(Sync.SyncEntityType.Catch, _ct)).Should().Be(Exact);

        var form = await EditAsync(id);
        form.Picker.Query = "löja";
        form.Picker.SpeciesId.Should().BeNull();
        await form.SaveCommand.ExecuteAsync(null);
        (await _catches.GetByIdAsync(id, _ct))!.LocalRevision.Should().Be(before.LocalRevision);
        form.Picker.SelectCommand.Execute(form.Picker.Results.Single(f => f.Scientific == "Coregonus albula"));
        await form.SaveCommand.ExecuteAsync(null);
        await RestartAsync();
        var saved = (await _catches.GetByIdAsync(id, _ct))!;
        saved.SpeciesId.Should().Be("urn:lsid:dyntaxa.se:Taxon:6000083");
        saved.Species.Should().Be("siklöja");
        saved.OriginalSpecies.Should().Be(Legacy);
        saved.CaughtAt.Should().Be(Exact);
        saved.IsPhotoUploadPending.Should().BeTrue();
        saved.ClientCreateId.Should().Be(before.ClientCreateId);
        var reopened = await EditAsync(id);
        reopened.Picker.Selection.Should().Contain("Coregonus albula");
        reopened.Picker.Query = "benlöja";
        reopened.Picker.SelectCommand.Execute(reopened.Picker.Results.First());
        await reopened.SaveCommand.ExecuteAsync(null);
        var corrected = (await _catches.GetByIdAsync(id, _ct))!;
        corrected.SpeciesId.Should().EndWith(":206120");
        corrected.OriginalSpecies.Should().Be(Legacy);
    }

    /// <summary>New detailed catches can be selected by an English coastal name offline.</summary>
    [Fact]
    public async Task SelectAndSave_UsesAcceptedIdentity()
    {
        await _db.ActivateAsync(_user, _ct);
        var trip = await _trips.AddAsync(new() { Name = "Coast", StartTime = Exact }, _ct);
        var form = new AddEditCatchViewModel(Substitute.For<IAppInteraction>(), Substitute.For<IAppNavigator>(),
            new(_catches, _trips, new CustomSpeciesStore(_db)), Substitute.For<IPhotoCaptureService>());
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = trip });
        form.Picker.Query = "Atlantic mackerel";
        form.Picker.SelectCommand.Execute(form.Picker.Results.Single());
        await form.SaveCommand.ExecuteAsync(null);
        await RestartAsync();
        var saved = (await _catches.GetAllAsync(_ct)).Single();
        saved.Species.Should().Be("makrill");
        saved.SpeciesId.Should().EndWith(":206243");
        saved.OriginalSpecies.Should().BeNull();
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = trip });
        form.Picker.SpeciesId.Should().BeNull();
    }

    /// <summary>Keep a correction received while editing notes, including an undone selection.</summary>
    [Fact]
    public async Task NoteEdit_RetainsNewerTimeAndUndoesSelection()
    {
        var id = await SeedAsync();
        var form = await EditAsync(id);
        var newer = (await _catches.GetByIdAsync(id, _ct))!;
        newer.CaughtAt = Exact.AddMinutes(1);
        await _catches.UpdateAsync(newer, _ct);
        form.Note = "Keep";
        form.Picker.Query = "zander";
        form.Picker.SelectCommand.Execute(form.Picker.Results.First());
        form.Picker.UndoCommand.Execute(null);
        await form.SaveCommand.ExecuteAsync(null);
        var saved = (await _catches.GetByIdAsync(id, _ct))!;
        saved.SpeciesId.Should().BeNull();
        saved.Species.Should().Be(Legacy);
        saved.CaughtAt.Should().Be(newer.CaughtAt);
        saved.Note.Should().Be("Keep");
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _db.CloseAsync();
        _root.Delete(true);
    }
}
