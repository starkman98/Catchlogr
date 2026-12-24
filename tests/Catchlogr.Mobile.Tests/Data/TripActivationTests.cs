using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Mobile.Tests.Photos;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Late UI work must never follow a reused local identifier into another activation.</summary>
public sealed class TripActivationTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly AccountSession _session = new();
    private readonly LocalDatabase _db;
    private readonly FishingTripLocalRepository _trips;
    private readonly CatchLocalRepository _fish;
    private readonly IFishingTripLocalRepository _delayed = Substitute.For<IFishingTripLocalRepository>();
    private readonly IAppNavigator _nav = Substitute.For<IAppNavigator>();
    private readonly IAppInteraction _ui = Substitute.For<IAppInteraction>();
    private readonly IPhotoCaptureService _photos = Substitute.For<IPhotoCaptureService>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Forward reads and writes to the real account databases with one controlled delay.</summary>
    public TripActivationTests()
    {
        _db = new(new() { RootDirectory = _root.FullName }, _session);
        _trips = new(_db);
        _fish = new(_db);
        _delayed.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(_ => _trips.GetByIdAsync(1, _ct));
        _delayed.UpdateAsync(Arg.Any<FishingTripLocalEntity>(), Arg.Any<CancellationToken>())
            .Returns(call => _trips.UpdateAsync(call.Arg<FishingTripLocalEntity>(), _ct));
    }

    private FishingTripDetailsViewModel Details() => new(_ui, _nav, _delayed, _fish,
        Substitute.For<ISyncOrchestrator>(), _photos, new(_session)) { TripLocalIdQuery = "1" };

    private async Task<FishingTripLocalEntity> SeedAsync(string name, bool? active = null, Guid? key = null)
    {
        await _db.ActivateAsync(Guid.NewGuid(), _ct);
        await _trips.SaveFromServerAsync(new()
        {
            Name = name, IsDirty = false, StartTime = DateTime.UtcNow.AddDays(-1),
            IsActive = active, ServerId = Guid.NewGuid().ToString(), ClientCreateId = key
        }, _ct);
        return (await _trips.GetByIdAsync(1, _ct))!;
    }

    private async Task PauseAsync()
    {
        _paused.TrySetResult();
        await _release.Task.WaitAsync(_ct);
    }

    private void DelayRead() => _delayed.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(async _ =>
    {
        var row = await _trips.GetByIdAsync(1, _ct);
        await PauseAsync();
        return row;
    });

    /// <summary>Legacy trips can have identical timing and no create key in both accounts.</summary>
    [Theory]
    [InlineData("end")]
    [InlineData("unknown")]
    [InlineData("keep")]
    [InlineData("active")]
    public async Task Resolution_SwitchDuringReadPreservesOtherTrip(string action)
    {
        bool? active = action == "active" ? true : null;
        await SeedAsync("Private", active);
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        DelayRead();
        var command = action switch
        {
            "unknown" => details.EndUnknownCommand,
            "keep" => details.KeepActiveCommand,
            _ => details.EndTripCommand
        };
        var pending = command.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await _db.CloseAsync(_ct);
        var other = await SeedAsync("Other", active);
        _release.SetResult();
        await pending;
        (await _trips.GetByIdAsync(1, _ct)).Should().BeEquivalentTo(other);
        details.Name.Should().Be("Private");
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>Returning to the same outing during a read keeps the angler’s choice.</summary>
    [Fact]
    public async Task Resolution_SameActivationCanReenterAndEnd()
    {
        await SeedAsync("Private");
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        DelayRead();
        var pending = details.KeepActiveCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        details.OnPageDisappearing();
        _delayed.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(_ => _trips.GetByIdAsync(1, _ct));
        await details.OnPageAppearingAsync(_ct);
        details.CanKeepActive.Should().BeTrue();
        _release.SetResult();
        await pending;
        details.CanKeepActive.Should().BeFalse();
        (await _trips.GetByIdAsync(1, _ct))!.IsActive.Should().BeTrue();
        await details.EndUnknownCommand.ExecuteAsync(null);
        var saved = await _trips.GetByIdAsync(1, _ct);
        saved!.IsActive.Should().BeFalse();
        saved.EndTime.Should().BeNull();
        await _nav.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
    }

    /// <summary>A delayed repository write must not acquire the new connection, even for the same login.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task End_SwitchAtWriteRejectsStaleEdit(bool sameUser)
    {
        var before = await SeedAsync("Private", true);
        var user = _db.ActiveUserId!.Value;
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        _delayed.UpdateAsync(Arg.Any<FishingTripLocalEntity>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await PauseAsync();
            await _trips.UpdateAsync(call.Arg<FishingTripLocalEntity>(), _ct);
        });
        var pending = details.EndUnknownCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await _db.CloseAsync(_ct);
        if (sameUser)
        {
            await _db.ActivateAsync(user, _ct);
            await details.OnPageAppearingAsync(_ct);
        }
        else before = await SeedAsync("Other", true);
        _release.SetResult();
        await pending;
        (await _trips.GetByIdAsync(1, _ct)).Should().BeEquivalentTo(before);
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>After a successful end the reload can race sign-out too.</summary>
    [Fact]
    public async Task End_SwitchDuringReloadDoesNotPopNewPage()
    {
        await SeedAsync("Private", true);
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        _delayed.UpdateAsync(Arg.Any<FishingTripLocalEntity>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await _trips.UpdateAsync(call.Arg<FishingTripLocalEntity>(), _ct);
            DelayRead();
        });
        var pending = details.EndTripCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await SeedAsync("Other");
        _release.SetResult();
        await pending;
        details.Name.Should().Be("Private");
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>A confirmation belongs to the displayed trip and its original photo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_ConfirmationOnlyAppliesToOriginalAccount(bool change)
    {
        await SeedAsync("Private");
        await AddFishAsync("first.jpg");
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        _ui.DisplayAlertAsync("Delete catch", Arg.Any<string>(), "Delete", "Cancel").Returns(async _ =>
        {
            await PauseAsync();
            return true;
        });
        var pending = details.DeleteCatchCommand.ExecuteAsync(details.Catches.Single());
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        if (change)
        {
            await SeedAsync("Other");
            await AddFishAsync("second.jpg");
        }
        _release.SetResult();
        await pending;
        if (change)
        {
            (await _fish.GetByIdAsync(1, _ct)).Should().Match<CatchLocalEntity>(fish => fish.LocalPhotoPath == "second.jpg");
            await _photos.DidNotReceiveWithAnyArgs().DeleteAsync("", _ct);
            details.Name.Should().Be("Private");
        }
        else
        {
            (await _fish.GetByIdAsync(1, _ct)).Should().BeNull();
            await _photos.Received().DeleteAsync("first.jpg", Arg.Any<CancellationToken>());
        }
    }

    private Task AddFishAsync(string path) => _fish.AddAsync(new()
    {
        FishingTripLocalId = 1, Species = "Pike", CaughtAt = DateTime.UtcNow, LocalPhotoPath = path
    }, _ct);

    /// <summary>Neither a pending load nor a new trip form can follow the login.</summary>
    [Theory]
    [InlineData("load")]
    [InlineData("save")]
    [InlineData("new")]
    public async Task Editor_SwitchDiscardsPrivateDraft(string stage)
    {
        await SeedAsync("Private", key: Guid.NewGuid());
        var editor = new AddEditFishingTripViewModel(_ui, _nav, new(stage == "new" ? _trips : _delayed, _session),
            Substitute.For<IDeviceLocationService>(), Substitute.For<ILocationSearchApiClient>(),
            Substitute.For<ILogger<AddEditFishingTripViewModel>>());
        await PrepareEditorAsync(editor, stage);
        editor.Note = "Private notes";
        Task? pending = null;
        if (stage != "new")
        {
            pending = editor.SaveCommand.ExecuteAsync(null);
            await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        }
        var other = await SeedAsync("Other", stage == "new" ? false : null, Guid.NewGuid());
        _release.SetResult();
        await (pending ?? editor.SaveCommand.ExecuteAsync(null));
        (await _trips.GetAllAsync(_ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(other);
        if (stage == "load") editor.Name.Should().NotBe("Private");
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "");
    }

    private async Task PrepareEditorAsync(AddEditFishingTripViewModel editor, string stage)
    {
        if (stage == "load") DelayRead();
        if (stage == "save")
        {
            var row = await _trips.GetByIdAsync(1, _ct);
            _delayed.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(row);
        }
        if (stage != "new") editor.LocalIdQuery = "1";
        if (stage == "save") DelayRead();
    }

    /// <summary>A late host result cannot replace the next draft's photo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Camera_DiscardSupersededResult(bool change)
    {
        await SeedAsync("Private");
        var editor = new AddEditCatchViewModel(_ui, _nav, new(_fish, _trips, new CustomSpeciesStore(_db)), _photos);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1 });
        _photos.CaptureAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await PauseAsync();
            return (string?)"camera.jpg";
        });
        var pending = editor.CapturePhotoCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        if (change) await SeedAsync("Other");
        else editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 2 });
        _release.SetResult();
        await pending;
        editor.LocalPhotoPath.Should().BeNull();
        editor.IsPhotoUploadPending.Should().BeFalse();
        if (change) await _photos.DidNotReceiveWithAnyArgs().DeleteAsync("", _ct);
        else await _photos.Received().DeleteAsync("camera.jpg", Arg.Any<CancellationToken>());
    }

    /// <summary>A save committed before logout must not pop a page after photo cleanup finishes.</summary>
    [Fact]
    public async Task CatchSave_AccountChangedDuringCleanupSkipsNavigation()
    {
        await SeedAsync("Private", true);
        var data = new CatchEditorData(_fish, _trips, new CustomSpeciesStore(_db)) { Session = _session };
        var editor = new AddEditCatchViewModel(_ui, _nav, data, _photos);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1 });
        editor.Species = "Pike";
        _photos.DeleteAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(_ => PauseAsync());
        var pending = editor.SaveCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        (await _fish.GetAllAsync(_ct)).Should().ContainSingle();
        await SeedAsync("Other", true);
        _release.SetResult();
        await pending;
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>Re-entering the same account does not revive pending confirmations or editor loads.</summary>
    [Fact]
    public async Task Reopen_DiscardsOldConfirmationAndPendingEditor()
    {
        var before = await SeedAsync("Private");
        await AddFishAsync("first.jpg");
        var user = _db.ActiveUserId!.Value;
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.DisplayAlertAsync("Delete catch", Arg.Any<string>(), "Delete", "Cancel").Returns(confirmation.Task);
        var delete = details.DeleteCatchCommand.ExecuteAsync(details.Catches.Single());
        DelayRead();
        var editor = new AddEditFishingTripViewModel(_ui, _nav, new(_delayed, _session),
            Substitute.For<IDeviceLocationService>(), Substitute.For<ILocationSearchApiClient>(),
            Substitute.For<ILogger<AddEditFishingTripViewModel>>()) { LocalIdQuery = "1" };
        var save = editor.SaveCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await _db.CloseAsync(_ct);
        await _db.ActivateAsync(user, _ct);
        confirmation.SetResult(true);
        _release.SetResult();
        await Task.WhenAll(delete, save);
        (await _trips.GetByIdAsync(1, _ct)).Should().BeEquivalentTo(before);
        (await _fish.GetAllAsync(_ct)).Should().ContainSingle();
        await _photos.DidNotReceiveWithAnyArgs().DeleteAsync("", _ct);
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
    }

    /// <summary>Saving after a replacement preserves the committed capture through late commands.</summary>
    [Fact]
    public async Task Camera_ReplacementThenSavePreservesCommittedFile()
    {
        var editor = await ReplacePhotoAsync();
        var replacement = editor.LocalPhotoPath!;
        await editor.SaveCommand.ExecuteAsync(null);
        await editor.RemovePhotoCommand.ExecuteAsync(null);
        await editor.CapturePhotoCommand.ExecuteAsync(null);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 2 });
        File.Exists(replacement).Should().BeTrue();
        _root.GetFiles("*.jpg", SearchOption.AllDirectories).Should().ContainSingle();
        (await _fish.GetAllAsync(_ct)).Single().LocalPhotoPath.Should().Be(replacement);
        await _nav.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
    }

    /// <summary>Cancel retires the final draft capture and prevents further mutations.</summary>
    [Fact]
    public async Task Camera_ReplacementThenCancelRemovesDraftFiles()
    {
        var editor = await ReplacePhotoAsync();
        await editor.CancelCommand.ExecuteAsync(null);
        await editor.CapturePhotoCommand.ExecuteAsync(null);
        await editor.SaveCommand.ExecuteAsync(null);
        _root.GetFiles("*.jpg", SearchOption.AllDirectories).Should().BeEmpty();
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _nav.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
    }

    private async Task<AddEditCatchViewModel> ReplacePhotoAsync()
    {
        await SeedAsync("Private", true);
        var picker = Substitute.For<IPhotoPicker>();
        picker.IsCaptureSupported.Returns(true);
        var photo = Substitute.For<ICapturedPhoto>();
        photo.FileName.Returns("fish.jpg");
        photo.OpenReadAsync().Returns(_ => new MemoryStream([1, 2, 3]));
        picker.CapturePhotoAsync().Returns(photo);
        var editor = CatchForm(new PhotoCaptureService(picker, _db));
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1 });
        editor.Species = "Pike";
        await editor.CapturePhotoCommand.ExecuteAsync(null);
        var original = editor.LocalPhotoPath!;
        photo.OpenReadAsync().Returns(_ => new PausedPhotoStream(_ => PauseAsync()));
        var replacing = editor.CapturePhotoCommand.ExecuteAsync(null);
        try
        {
            await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
            editor.IsBusy.Should().BeTrue();
            await editor.SaveCommand.ExecuteAsync(null);
            await editor.CancelCommand.ExecuteAsync(null);
            await editor.RemovePhotoCommand.ExecuteAsync(null);
            File.Exists(original).Should().BeTrue();
        }
        finally
        {
            _release.TrySetResult();
            await replacing;
        }
        editor.IsBusy.Should().BeFalse();
        _root.GetFiles("*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        File.Exists(original).Should().BeFalse();
        var replacement = editor.LocalPhotoPath!;
        File.Exists(replacement).Should().BeTrue();
        return editor;
    }

    private AddEditCatchViewModel CatchForm(IPhotoCaptureService photos, ICatchLocalRepository? repo = null) =>
        new(_ui, _nav, new(repo ?? _fish, _trips, new CustomSpeciesStore(_db)) { Session = _session }, photos);

    /// <summary>A delayed Shell query must not display the next login's matching local catch.</summary>
    [Fact]
    public async Task Editor_QueryAfterSwitchNeverDisplaysForeignData()
    {
        await SeedAsync("Private", true);
        await AddFishAsync("first.jpg");
        var repo = Substitute.For<ICatchLocalRepository>();
        var editor = CatchForm(_photos, repo);
        await SeedAsync("Other", true);
        await AddFishAsync("other.jpg");
        var foreign = (await _fish.GetByIdAsync(1, _ct))!;
        foreign.Note = "Other notes";
        repo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(foreign);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1, ["catchLocalId"] = 1 });
        editor.LocalPhotoPath.Should().BeNull();
        editor.Note.Should().BeNull();
        editor.CanSave.Should().BeFalse();
    }

    /// <summary>Pending photo retirement belongs only to the catch being edited.</summary>
    [Fact]
    public async Task Editor_NewQueryDoesNotDeletePreviousCatchPhoto()
    {
        await SeedAsync("Private", true);
        await AddFishAsync("first.jpg");
        await AddFishAsync("second.jpg");
        var repo = Substitute.For<ICatchLocalRepository>();
        var first = await _fish.GetByIdAsync(1, _ct);
        var second = await _fish.GetByIdAsync(2, _ct);
        repo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(first);
        repo.GetByIdAsync(2, Arg.Any<CancellationToken>()).Returns(second);
        repo.UpdateAsync(Arg.Any<CatchLocalEntity>(), Arg.Any<CancellationToken>())
            .Returns(call => _fish.UpdateAsync(call.Arg<CatchLocalEntity>(), _ct));
        var editor = CatchForm(_photos, repo);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1, ["catchLocalId"] = 1 });
        await editor.RemovePhotoCommand.ExecuteAsync(null);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1, ["catchLocalId"] = 2 });
        editor.Note = "Second";
        await editor.SaveCommand.ExecuteAsync(null);
        (await _fish.GetByIdAsync(2, _ct))!.Note.Should().Be("Second");
        await _photos.DidNotReceive().DeleteAsync("first.jpg", Arg.Any<CancellationToken>());
    }

    /// <summary>Late buttons on the outgoing page must not navigate or refresh under the next login.</summary>
    [Fact]
    public async Task Details_StaleCommandsIgnoreTheReplacementAccount()
    {
        await SeedAsync("Private", true);
        await AddFishAsync("first.jpg");
        var sync = Substitute.For<ISyncOrchestrator>();
        var details = new FishingTripDetailsViewModel(_ui, _nav, _trips, _fish, sync, _photos, new(_session))
            { TripLocalIdQuery = "1" };
        await details.OnPageAppearingAsync(_ct);
        var fish = details.Catches.Single();
        await SeedAsync("Other", true);
        await AddFishAsync("second.jpg");
        await details.EditTripCommand.ExecuteAsync(null);
        await details.SelectCatchCommand.ExecuteAsync(fish);
        await details.AddCatchCommand.ExecuteAsync(null);
        await details.ReturnToTripsCommand.ExecuteAsync(null);
        await details.SyncCommand.ExecuteAsync(null);
        await _nav.DidNotReceiveWithAnyArgs().GoToAsync("", _ct);
        await sync.DidNotReceiveWithAnyArgs().SyncAsync(_ct);
    }

    /// <summary>Departing for an editor invalidates the return triggered by an earlier End.</summary>
    [Fact]
    public async Task End_DepartureDuringReloadDoesNotPopEditor()
    {
        await SeedAsync("Private", true);
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        _delayed.UpdateAsync(Arg.Any<FishingTripLocalEntity>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await _trips.UpdateAsync(call.Arg<FishingTripLocalEntity>(), _ct);
            DelayRead();
        });
        var pending = details.EndTripCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await details.EditTripCommand.ExecuteAsync(null);
        details.OnPageDisappearing();
        _release.SetResult();
        await pending;
        await _nav.Received(1).GoToAsync("AddEditFishingTripPage?localId=1", Arg.Any<CancellationToken>());
        await _nav.DidNotReceive().GoToAsync("..", Arg.Any<CancellationToken>());
        (await _trips.GetByIdAsync(1, _ct))!.IsActive.Should().BeFalse();
    }

    /// <summary>Leaving after confirmation still retires the deleted catch's file without refreshing hidden details.</summary>
    [Fact]
    public async Task Delete_DepartureDuringWriteRemovesPhotoWithoutReload()
    {
        await SeedAsync("Private", true);
        var directory = Directory.CreateDirectory(Path.Combine(_db.ActiveAccountDirectory, "photos"));
        var path = Path.Combine(directory.FullName, "catch.jpg");
        await File.WriteAllBytesAsync(path, [1, 2, 3], _ct);
        await AddFishAsync(path);
        var catches = Substitute.For<ICatchLocalRepository>();
        catches.GetByTripIdAsync(1, Arg.Any<CancellationToken>()).Returns(_ => _fish.GetByTripIdAsync(1, _ct));
        catches.DeleteAsync(1, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await PauseAsync();
            await _fish.DeleteAsync(1, _ct);
        });
        var details = new FishingTripDetailsViewModel(_ui, _nav, _delayed, catches, Substitute.For<ISyncOrchestrator>(),
            new PhotoCaptureService(Substitute.For<IPhotoPicker>(), _db), new(_session)) { TripLocalIdQuery = "1" };
        await details.OnPageAppearingAsync(_ct);
        _ui.DisplayAlertAsync("Delete catch", Arg.Any<string>(), "Delete", "Cancel").Returns(true);
        var pending = details.DeleteCatchCommand.ExecuteAsync(details.Catches.Single());
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        details.OnPageDisappearing();
        _release.SetResult();
        await pending;

        (await _fish.GetByIdAsync(1, _ct)).Should().BeNull();
        File.Exists(path).Should().BeFalse();
        await _delayed.Received(1).GetByIdAsync(1, Arg.Any<CancellationToken>());
    }

    /// <summary>Leaving details revokes the outstanding confirmation even if the login remains active.</summary>
    [Fact]
    public async Task Delete_DepartureDuringConfirmationPreservesPhotoAndRow()
    {
        await SeedAsync("Private", true);
        await AddFishAsync("first.jpg");
        var details = Details();
        await details.OnPageAppearingAsync(_ct);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.DisplayAlertAsync("Delete catch", Arg.Any<string>(), "Delete", "Cancel").Returns(answer.Task);
        var pending = details.DeleteCatchCommand.ExecuteAsync(details.Catches.Single());
        details.OnPageDisappearing();
        answer.SetResult(true);
        await pending;
        (await _fish.GetAllAsync(_ct)).Should().ContainSingle();
        await _photos.DidNotReceiveWithAnyArgs().DeleteAsync("", _ct);
    }

    /// <summary>A read that outlives the login cannot repopulate the catch editor.</summary>
    [Fact]
    public async Task Editor_SwitchDuringCatchReadDiscardsPrivateResult()
    {
        await SeedAsync("Private", true);
        await AddFishAsync("first.jpg");
        var first = await _fish.GetByIdAsync(1, _ct);
        var repo = Substitute.For<ICatchLocalRepository>();
        var pending = new TaskCompletionSource<CatchLocalEntity?>();
        repo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(pending.Task);
        var editor = CatchForm(_photos, repo);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1, ["catchLocalId"] = 1 });
        editor.IsBusy.Should().BeTrue();
        await SeedAsync("Other", true);
        pending.SetResult(first);
        editor.IsBusy.Should().BeFalse();
        editor.CanSave.Should().BeFalse();
        editor.LocalPhotoPath.Should().BeNull();
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync("", "", "");
    }

    /// <summary>Changing an unsaved draft releases its private capture without affecting saved rows.</summary>
    [Fact]
    public async Task Editor_NewQueryRetiresOnlyUncommittedCapture()
    {
        await SeedAsync("Private", true);
        var editor = CatchForm(_photos);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1 });
        _photos.CaptureAsync(Arg.Any<CancellationToken>()).Returns("draft.jpg");
        await editor.CapturePhotoCommand.ExecuteAsync(null);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 2 });
        editor.LocalPhotoPath.Should().BeNull();
        await _photos.Received(1).DeleteAsync("draft.jpg", Arg.Any<CancellationToken>());
    }

    /// <summary>A pending discard cannot race a save of the same draft path.</summary>
    [Fact]
    public async Task Cancel_DuringPhotoCleanupBlocksSave()
    {
        await SeedAsync("Private", true);
        var editor = CatchForm(_photos);
        editor.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1 });
        editor.Species = "Pike";
        _photos.CaptureAsync(Arg.Any<CancellationToken>()).Returns("draft.jpg");
        await editor.CapturePhotoCommand.ExecuteAsync(null);
        _photos.DeleteAsync("draft.jpg", Arg.Any<CancellationToken>()).Returns(_ => PauseAsync());
        var cancelling = editor.CancelCommand.ExecuteAsync(null);
        await _paused.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await editor.SaveCommand.ExecuteAsync(null);
        _release.SetResult();
        await cancelling;
        (await _fish.GetAllAsync(_ct)).Should().BeEmpty();
        await _nav.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
    }

    /// <summary>A tally selection still held by the panel cannot navigate under another login.</summary>
    [Fact]
    public async Task Detail_OnlyOpensInOriginalActivation()
    {
        var trip = await SeedAsync("Private", true);
        var choices = Substitute.For<ICustomSpeciesStore>();
        choices.Scope.Returns(new object());
        var panel = new TallyPanel(Substitute.For<ITallyStore>(), choices, new(choices, _ui), _ui,
            Substitute.For<ILogger<TallyPanel>>());
        var details = new FishingTripDetailsViewModel(_ui, _nav, _trips, _fish, Substitute.For<ISyncOrchestrator>(),
            _photos, new(_session), panel) { TripLocalIdQuery = "1" };
        var source = new DetailSource(Guid.NewGuid(), Guid.NewGuid(), "First");
        var row = new TallyRow { Label = "Pike", Sources = [source], Selected = source };
        panel.Display(trip, [row], details.LoadAsync);
        await details.DetailCommand.ExecuteAsync(row);
        await SeedAsync("Other", true);
        await details.DetailCommand.ExecuteAsync(row);
        await _nav.Received(1).GoToAsync($"{AppRoutes.NewCatch(1)}&tally={source.Tally}&source={source.Addition}",
            Arg.Any<CancellationToken>());
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        await _db.CloseAsync();
        _root.Delete(true);
    }
}
