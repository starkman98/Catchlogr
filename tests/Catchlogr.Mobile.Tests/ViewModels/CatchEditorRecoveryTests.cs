using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.ViewModels;

/// <summary>Loading an edit must never turn unread data into a writable blank catch.</summary>
public sealed class CatchEditorRecoveryTests
{
    private readonly ICatchLocalRepository _catches = Substitute.For<ICatchLocalRepository>();
    private readonly IAppInteraction _ui = Substitute.For<IAppInteraction>();
    private readonly IAppNavigator _nav = Substitute.For<IAppNavigator>();

    private AddEditCatchViewModel CreateForm() => new(_ui, _nav,
        new(_catches, Substitute.For<ICatchTripRepository>(), Substitute.For<ICustomSpeciesStore>()), Substitute.For<IPhotoCaptureService>());

    private static void Open(AddEditCatchViewModel form) =>
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = 1, ["catchLocalId"] = 7 });

    /// <summary>Missing records and failed reads both leave Cancel available and Save disabled.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnavailableRow_AllowsCancelButNotSave(bool failed)
    {
        _catches.GetByIdAsync(7, Arg.Any<CancellationToken>()).Returns(failed
            ? Task.FromException<CatchLocalEntity?>(new IOException("private storage path"))
            : Task.FromResult<CatchLocalEntity?>(null));
        var form = CreateForm();
        Open(form);
        form.IsBusy.Should().BeFalse();
        form.SaveCommand.CanExecute(null).Should().BeFalse();
        await _ui.Received().DisplayAlertAsync("Catch unavailable",
            Arg.Is<string>(text => !text.Contains("private storage path")), "OK");
        await form.SaveCommand.ExecuteAsync(null);
        await _catches.Received(1).GetByIdAsync(7, Arg.Any<CancellationToken>());
        form.CancelCommand.CanExecute(null).Should().BeTrue();
        await form.CancelCommand.ExecuteAsync(null);
        await _nav.Received().GoToAsync("..", Arg.Any<CancellationToken>());
    }

    /// <summary>A late read for the same ID cannot release the current load's guard.</summary>
    [Fact]
    public async Task ReopenWhileLoading_IgnoresSupersededResult()
    {
        var first = new TaskCompletionSource<CatchLocalEntity?>();
        var next = new TaskCompletionSource<CatchLocalEntity?>();
        _catches.GetByIdAsync(7, Arg.Any<CancellationToken>()).Returns(first.Task, next.Task);
        var form = CreateForm();
        Open(form);
        Open(form);
        first.SetResult(new() { Species = "older" });
        form.IsBusy.Should().BeTrue();
        form.SaveCommand.CanExecute(null).Should().BeFalse();
        form.Species.Should().BeEmpty();
        next.SetResult(new() { Species = "current", FishingTripLocalId = 1 });
        form.IsBusy.Should().BeFalse();
        form.SaveCommand.CanExecute(null).Should().BeTrue();
        form.Species.Should().Be("current");
        await _ui.DidNotReceiveWithAnyArgs().DisplayAlertAsync(default!, default!, default!);
    }
}
