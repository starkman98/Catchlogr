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
using Microsoft.Extensions.Logging;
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
            new(_catches, _trips, new CustomSpeciesStore(_db), new SpeciesPreferences(_db)), Substitute.For<IPhotoCaptureService>());
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        form.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(form.IsEditMode))
                loaded.TrySetResult();
        };
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["catchLocalId"] = id });
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await form.Picker.RefreshCommand.ExecutionTask!;
        return form;
    }

    /// <summary>Even same-name private entries are distinguishable without promoting the text.</summary>
    [Fact]
    public async Task PrivateChoice_DistinguishesDuplicatesAndPreservesLegacyOnCorrection()
    {
        var id = await SeedAsync();
        var form = await EditAsync(id);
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
        picker.Results.Where(c => c.Private != null).Select(c => c.Description).Should().HaveCount(2).And.OnlyHaveUniqueItems();
        picker.Results.Should().Contain(c => c.Fish != null);
        await picker.SelectCommand.ExecuteAsync(picker.Results.Single(c => c.Private?.Entry.Id == first));
        await form.SaveCommand.ExecuteAsync(null);
        await RestartAsync();
        var saved = (await _catches.GetByIdAsync(id, _ct))!;
        saved.CustomSpeciesId.Should().Be(first);
        saved.SpeciesId.Should().BeNull();
        saved.OriginalSpecies.Should().Be(Legacy);
        var reopened = await EditAsync(id);
        reopened.Picker.Query = "benlöja";
        await reopened.Picker.SelectCommand.ExecuteAsync(reopened.Picker.Results.First());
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
        var picker = await OpenPickerAsync(_db);
        picker.Query = "zander";
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.Single());
        var stale = picker.Results.Single();
        picker.Query = "Test fish";
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        var id = picker.CustomSpeciesId;
        picker.Query = "Test fish";
        picker.Results.Where(c => c.Private != null).Should().ContainSingle();
        picker.Selection.Should().Contain("Test fish");
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await picker.ToggleFavouriteCommand.ExecuteAsync(stale);
        await picker.SelectCommand.ExecuteAsync(stale);
        (await new SpeciesPreferences(_db).ReadAsync(_db.Connection, _ct)).Should().BeEmpty();
        picker.Results.Should().OnlyContain(r => !r.Favourite);
        picker.Query.Should().BeEmpty();
        picker.Selection.Should().BeNull();
        picker.CustomSpeciesId.Should().BeNull();
        picker.Results.Where(c => c.Private != null).Should().BeEmpty();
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
            (await new SpeciesPreferences(other).ReadAsync(other.Connection, _ct)).Should().BeEmpty();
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

    /// <summary>A used alias resolves to its accepted identity on the next offline visit.</summary>
    [Fact]
    public async Task RecentSelection_SurvivesRestart()
    {
        var id = await SeedAsync();
        var form = await EditAsync(id);
        form.Picker.Query = "Perca lucioperca";
        var fish = form.Picker.Results.Single();
        await form.Picker.SelectCommand.ExecuteAsync(fish);
        await RestartAsync();
        var reopened = await EditAsync(id);
        reopened.Picker.Results.First().Key.Should().Be(fish.Key);
    }

    private async Task<SpeciesPickerViewModel> OpenPickerAsync(LocalDatabase db)
    {
        var picker = new SpeciesPickerViewModel(new CustomSpeciesStore(db), preferences: new SpeciesPreferences(db));
        await picker.RefreshCommand.ExecuteAsync(null);
        return picker;
    }

    /// <summary>Pin overlapping identities, repeat a selection and unpin offline without losing recency.</summary>
    [Fact]
    public async Task FavouriteAndRecent_PreserveCollisionsAndUseOrder()
    {
        await _db.ActivateAsync(_user, _ct);
        var picker = await OpenPickerAsync(_db);
        picker.Query = "gös";
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        var custom = picker.Results.First();
        await picker.ToggleFavouriteCommand.ExecuteAsync(custom);
        picker.Query = "Perca lucioperca";
        var fish = picker.Results.Single();
        await picker.SelectCommand.ExecuteAsync(fish);
        picker.Results.Take(2).Select(r => r.Key).Should().Equal(custom.Key, fish.Key);
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results[1]);
        await RestartAsync();
        picker = await OpenPickerAsync(_db);
        picker.Results.Take(2).Should().OnlyContain(r => r.Favourite);
        picker.Results.Take(2).Select(r => r.Key).Should().Equal(fish.Key, custom.Key);
        await picker.SelectCommand.ExecuteAsync(picker.Results[1]);
        picker.CustomSpeciesId.Should().Be(custom.Private!.Entry.Id);
        picker.Results.First().Key.Should().Be(custom.Key);
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.First());
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.First());
        await RestartAsync();
        picker = await OpenPickerAsync(_db);
        picker.Results.Take(2).Select(r => r.Key).Should().Equal(custom.Key, fish.Key);
        picker.Results.Should().OnlyContain(r => !r.Favourite);
        picker.Query = "gös";
        picker.Results.Select(r => r.Key).Should().OnlyHaveUniqueItems().And.Contain([custom.Key, fish.Key]);
    }

    /// <summary>Even a broad alias search can reach every matching identity.</summary>
    [Fact]
    public async Task More_ExposesAllMatchesAndResetsOnSearch()
    {
        await _db.ActivateAsync(_user, _ct);
        var picker = await OpenPickerAsync(_db);
        picker.Query = "a";
        var matches = Catchlogr.Application.Services.FishCatalogue.Search("a");
        picker.HasMore.Should().BeTrue();
        for (var i = 0; i < matches.Count && picker.HasMore; i++)
            picker.MoreCommand.Execute(null);
        picker.Results.Select(r => r.Key).Should().Equal(matches.Select(f => f.Id));
        var last = picker.Results.Last();
        await picker.ToggleFavouriteCommand.ExecuteAsync(last);
        picker.Results.First().Key.Should().Be(last.Key);
        picker.Query = "zander";
        picker.Results.Single().Fish!.Scientific.Should().Be("Sander lucioperca");
    }

    /// <summary>A failed preference write leaves the visible state truthful and can be retried.</summary>
    [Fact]
    public async Task Favourite_RetriesAfterStorageFailure()
    {
        await _db.ActivateAsync(_user, _ct);
        var picker = await OpenPickerAsync(_db);
        picker.Query = "zander";
        await _db.Connection.ExecuteAsync("CREATE TRIGGER unavailable BEFORE INSERT ON SpeciesPreference BEGIN SELECT RAISE(ABORT, 'busy'); END");
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.Single());
        picker.PrivateError.Should().NotBeNull();
        picker.Results.Single().Favourite.Should().BeFalse();
        await _db.Connection.ExecuteAsync("DROP TRIGGER unavailable");
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.Single());
        picker.PrivateError.Should().BeNull();
        picker.Results.Single().Favourite.Should().BeTrue();
    }

    /// <summary>Do not guess pin status when history is unavailable. Reopening restores it.</summary>
    [Fact]
    public async Task Favourite_ReadFailureKeepsSearchAndRecovers()
    {
        await _db.ActivateAsync(_user, _ct);
        var picker = await OpenPickerAsync(_db);
        picker.Query = "zander";
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.Single());
        await _db.Connection.ExecuteAsync("ALTER TABLE SpeciesPreference RENAME TO Unavailable");
        await picker.RefreshCommand.ExecuteAsync(null);
        picker.Query = "Perca lucioperca";
        picker.ReadError.Should().NotBeNull();
        picker.CanFavourite.Should().BeFalse();
        picker.Results.Single().Fish!.Name.Should().Be("gös");
        await _db.Connection.ExecuteAsync("ALTER TABLE Unavailable RENAME TO SpeciesPreference");
        await picker.RefreshCommand.ExecuteAsync(null);
        picker.ReadError.Should().BeNull();
        picker.Results.Single().Favourite.Should().BeTrue();
        picker.Query = "";
        picker.MoreCommand.Execute(null);
        picker.Results.Count.Should().BeGreaterThan(8);
        await picker.SelectCommand.ExecuteAsync(picker.Results.First());
        picker.Results.Should().HaveCount(8);
    }

    /// <summary>A transient read failure must not discard a later selection or change a pin.</summary>
    [Fact]
    public async Task SelectionAfterFailedRead_PreservesPinsAndReordersOnRestart()
    {
        await _db.ActivateAsync(_user, _ct);
        var picker = await OpenPickerAsync(_db);
        foreach (var query in new[] { "zander", "Atlantic mackerel" })
        {
            picker.Query = query;
            await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.Single());
            await picker.SelectCommand.ExecuteAsync(picker.Results.Single());
        }
        picker.Results.First().Fish!.Name.Should().Be("makrill");
        await _db.Connection.ExecuteAsync("ALTER TABLE SpeciesPreference RENAME TO Unavailable");
        await picker.RefreshCommand.ExecuteAsync(null);
        await _db.Connection.ExecuteAsync("ALTER TABLE Unavailable RENAME TO SpeciesPreference");
        picker.Query = "Perca lucioperca";
        picker.CanFavourite.Should().BeFalse();
        await picker.SelectCommand.ExecuteAsync(picker.Results.Single());
        picker.CanFavourite.Should().BeFalse();
        await RestartAsync();
        picker = await OpenPickerAsync(_db);
        picker.Results.Take(2).Should().OnlyContain(r => r.Favourite);
        picker.Results.Take(2).Select(r => r.Fish!.Name).Should().Equal("gös", "makrill");
    }

    /// <summary>A late history snapshot must retain the private choice made during loading.</summary>
    [Fact]
    public async Task SelectionDuringDelayedRead_PrivateCreationSurvivesRestart()
    {
        await _db.ActivateAsync(_user, _ct);
        var picker = await OpenPickerAsync(_db);
        picker.Query = "zander";
        await picker.ToggleFavouriteCommand.ExecuteAsync(picker.Results.Single());
        picker.Query = "Atlantic mackerel";
        await picker.SelectCommand.ExecuteAsync(picker.Results.Single());

        var preferences = new SpeciesPreferences(_db);
        var snapshot = await preferences.ReadAsync(_db.Connection, _ct);
        var pending = new TaskCompletionSource<List<SpeciesPreference>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = Substitute.For<ISpeciesPreferences>();
        delayed.ReadAsync(_db.Connection, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            loading.SetResult();
            return pending.Task;
        });
        delayed.UpdateAsync(_db.Connection, Arg.Any<string>(), null, Arg.Any<CancellationToken>())
            .Returns(call => preferences.UpdateAsync(_db.Connection, call.Arg<string>(), null, call.Arg<CancellationToken>()));
        picker = new SpeciesPickerViewModel(new CustomSpeciesStore(_db), preferences: delayed);
        var refresh = picker.RefreshCommand.ExecuteAsync(null);
        await loading.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        picker.Query = "Private fish";
        picker.ShowCreate.Should().BeTrue();
        await picker.CreatePrivateCommand.ExecuteAsync(null);
        var created = picker.CustomSpeciesId!.Value;
        pending.SetResult(snapshot);
        await refresh;
        var order = picker.Results.Take(3).Select(r => r.Key).ToArray();
        await RestartAsync();
        picker = await OpenPickerAsync(_db);
        picker.Results.First().Favourite.Should().BeTrue();
        picker.Results.First().Fish!.Name.Should().Be("gös");
        (picker.Results[1].Private?.Entry.Id).Should().Be(created);
        picker.Results[2].Fish!.Name.Should().Be("makrill");
        picker.Results.Take(3).Select(r => r.Key).Should().Equal(order);
    }

    /// <summary>Report the failed operation without forwarding storage exceptions or user input.</summary>
    [Fact]
    public async Task PickerDiagnostics_ExcludeSensitiveDetails()
    {
        var logger = Substitute.For<ILogger<SpeciesPickerViewModel>>();
        var store = Substitute.For<ICustomSpeciesStore>();
        var preferences = Substitute.For<ISpeciesPreferences>();
        var scope = new object();
        store.Scope.Returns(scope);
        var failure = new IOException("/private/root/secret-name");
        store.ListAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<List<CustomSpeciesDto>>(failure));
        preferences.ReadAsync(scope, Arg.Any<CancellationToken>()).Returns(Task.FromException<List<SpeciesPreference>>(failure));
        preferences.UpdateAsync(scope, Arg.Any<string>(), null, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SpeciesPreference>(failure));
        var picker = new SpeciesPickerViewModel(store, preferences: preferences, logger: logger);
        await picker.RefreshCommand.ExecuteAsync(null);
        picker.Query = "zander";
        await picker.SelectCommand.ExecuteAsync(picker.Results.Single());
        var warnings = logger.ReceivedCalls().Select(call => call.GetArguments()).ToArray();
        warnings.Select(args => args[2]!.ToString()).Should().Equal(
            "Species picker read private choices failed (IOException).",
            "Species picker read preferences failed (IOException).",
            "Species picker record selection failed (IOException).");
        warnings.Should().OnlyContain(args => args[3] == null);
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
        await _db.Connection.ExecuteAsync("DROP TABLE SpeciesPreference");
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
        await form.Picker.SelectCommand.ExecuteAsync(form.Picker.Results.Single(f => f.Fish != null && f.Fish.Scientific == "Coregonus albula"));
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
        await reopened.Picker.SelectCommand.ExecuteAsync(reopened.Picker.Results.First());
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
            new(_catches, _trips, new CustomSpeciesStore(_db), new SpeciesPreferences(_db)), Substitute.For<IPhotoCaptureService>());
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = trip });
        await form.Picker.RefreshCommand.ExecutionTask!;
        form.Picker.Query = "Atlantic mackerel";
        await form.Picker.SelectCommand.ExecuteAsync(form.Picker.Results.Single());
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
        await form.Picker.SelectCommand.ExecuteAsync(form.Picker.Results.First());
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
