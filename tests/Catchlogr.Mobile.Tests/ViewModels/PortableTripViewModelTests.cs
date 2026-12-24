using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.ViewModels;

/// <summary>Exercises trip editing through the portable host boundaries.</summary>
public sealed class PortableTripViewModelTests
{
    /// <summary>Saving a new trip persists UTC values before navigating back.</summary>
    [Fact]
    public async Task SaveCommand_NewTrip_PersistsUtcAndNavigatesBack()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var navigator = Substitute.For<IAppNavigator>();
        var sut = Create(repository, navigator);
        sut.Name = "Evening trip";
        sut.StartDate = new DateTime(2026, 11, 8);
        sut.StartTimeOfDay = TimeSpan.FromHours(17);
        var expectedTime = DateTime.SpecifyKind(sut.StartDate + sut.StartTimeOfDay, DateTimeKind.Local).ToUniversalTime();

        await sut.SaveCommand.ExecuteAsync(null);

        await repository.Received(1).AddAsync(Arg.Is<FishingTripLocalEntity>(trip =>
            trip.Name == "Evening trip" && trip.StartTime == expectedTime && trip.StartTime.Kind == DateTimeKind.Utc),
            Arg.Any<CancellationToken>());
        await navigator.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
    }

    /// <summary>Invalid input stays on the form and displays the existing validation message.</summary>
    [Fact]
    public async Task SaveCommand_EmptyName_ShowsValidationWithoutSaving()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var navigator = Substitute.For<IAppNavigator>();
        var interaction = Substitute.For<IAppInteraction>();
        var sut = Create(repository, navigator, interaction);
        sut.Name = "";

        await sut.SaveCommand.ExecuteAsync(null);

        await interaction.Received(1).DisplayAlertAsync("Validation", "Name is required.", "OK");
        await repository.DidNotReceive().AddAsync(Arg.Any<FishingTripLocalEntity>(), Arg.Any<CancellationToken>());
        await navigator.DidNotReceive().GoToAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Platform permission failures retain their user-facing meaning in Core.</summary>
    [Fact]
    public async Task CaptureLocation_PermissionDenied_PreservesExistingCoordinates()
    {
        var location = Substitute.For<IDeviceLocationService>();
        location.GetCurrentLocationAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DeviceLocationCapture?>(new DevicePermissionException("Denied")));
        var sut = Create(Substitute.For<IFishingTripLocalRepository>(), Substitute.For<IAppNavigator>(), location: location);
        sut.Latitude = 60;
        sut.Longitude = 15;

        await sut.CaptureCurrentLocationCommand.ExecuteAsync(null);

        sut.LocationStatus.Should().Be("Location permission was denied. You can still save the trip.");
        sut.Latitude.Should().Be(60);
        sut.Longitude.Should().Be(15);
        sut.IsLocating.Should().BeFalse();
    }

    /// <summary>A blank outing needs no input or fish.</summary>
    [Fact]
    public async Task SaveDefaultsStartsTripOffline()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var sut = Create(repository, Substitute.For<IAppNavigator>());
        await sut.SaveCommand.ExecuteAsync(null);
        await repository.Received().AddAsync(Arg.Is<FishingTripLocalEntity>(t =>
            t.Name.Length > 0 && t.EndTime == null && t.LocationName == null), Arg.Any<CancellationToken>());
    }

    /// <summary>Editing an unknown end keeps it closed until a valid correction is supplied.</summary>
    [Fact]
    public async Task EditUnknownEnd_RequiresStrictlyLaterCorrection()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var row = new FishingTripLocalEntity { Id = 1, Name = "A", IsActive = false, StartTime = DateTime.UtcNow.AddDays(-2) };
        repository.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(row);
        var sut = Create(repository, Substitute.For<IAppNavigator>());
        sut.LocalIdQuery = "1";
        sut.Note = "Quiet";
        await sut.SaveCommand.ExecuteAsync(null);
        row.Note.Should().Be("Quiet");
        row.IsActive.Should().BeFalse();
        sut.HasEndDate = true;
        sut.EndDate = sut.StartDate;
        sut.EndTimeOfDay = sut.StartTimeOfDay;
        await sut.SaveCommand.ExecuteAsync(null);
        row.EndTime.Should().BeNull();
        sut.EndDate = sut.StartDate.AddDays(1);
        await sut.SaveCommand.ExecuteAsync(null);
        row.EndTime.Should().Be(row.StartTime.AddDays(1));
        row.IsActive.Should().BeFalse();
    }

    /// <summary>Local plan pickers round-trip UTC independently of actual end controls.</summary>
    [Fact]
    public async Task EditAndRemovePlan()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var row = new FishingTripLocalEntity
        {
            Id = 1, Name = "Reeds", IsActive = true, StartTime = DateTime.UtcNow.AddDays(-2),
            PlannedEndTime = DateTime.UtcNow.Date.AddDays(1)
        };
        repository.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(row);
        var sut = Create(repository, Substitute.For<IAppNavigator>());
        sut.LocalIdQuery = "1";
        sut.HasPlan.Should().BeTrue();
        var original = row.PlannedEndTime;
        sut.PlanDate = sut.PlanDate.AddDays(1);
        await sut.SaveCommand.ExecuteAsync(null);
        row.PlannedEndTime.Should().Be(original!.Value.AddDays(1));
        row.EndTime.Should().BeNull();
        sut.HasPlan = false;
        await sut.SaveCommand.ExecuteAsync(null);
        row.PlannedEndTime.Should().BeNull();
        row.IsActive.Should().BeTrue();
    }

    /// <summary>Returning to an old editor cannot clear an end recorded from the reminder.</summary>
    [Fact]
    public async Task StaleEditorPreservesActualEnd()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var row = new FishingTripLocalEntity { Id = 1, Name = "Reeds", IsActive = true };
        repository.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(row);
        var sut = Create(repository, Substitute.For<IAppNavigator>());
        sut.LocalIdQuery = "1";
        row.IsActive = false;
        row.EndTime = DateTime.UtcNow;
        await sut.SaveCommand.ExecuteAsync(null);
        row.EndTime.Should().NotBeNull();
        await repository.DidNotReceive().UpdateAsync(row, Arg.Any<CancellationToken>());
    }

    /// <summary>Note edits keep the latest plan. Conflicting plan edits require review.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task DownloadWhileEditing(bool remove, bool changePlan)
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var original = DateTime.UtcNow.Date.AddDays(1);
        var row = new FishingTripLocalEntity
        {
            Id = 1, Name = "Reeds", IsActive = true, StartTime = original.AddDays(-1), PlannedEndTime = original
        };
        repository.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(row);
        var ui = Substitute.For<IAppInteraction>();
        var sut = Create(repository, Substitute.For<IAppNavigator>(), ui);
        sut.LocalIdQuery = "1";
        sut.Note = "Quiet";
        if (changePlan) sut.PlanDate = sut.PlanDate.AddDays(1);
        DateTime? latest = remove ? null : original.AddHours(2);
        row.PlannedEndTime = latest;
        await sut.SaveCommand.ExecuteAsync(null);
        row.PlannedEndTime.Should().Be(latest);
        await repository.Received(changePlan ? 0 : 1).UpdateAsync(row, Arg.Any<CancellationToken>());
        if (changePlan)
            await ui.Received().DisplayAlertAsync("Trip", Arg.Is<string>(s => s.Contains("plan")), "OK");
        else
            row.Note.Should().Be("Quiet");
    }

    /// <summary>A slower previous query cannot replace the current trip's private fields.</summary>
    [Fact]
    public async Task Edit_SupersededLoadCannotOverwriteSelectedTrip()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var first = new TaskCompletionSource<FishingTripLocalEntity?>();
        var trip = new FishingTripLocalEntity { Id = 2, Name = "Second", StartTime = DateTime.UtcNow.AddDays(-1) };
        repository.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(first.Task);
        repository.GetByIdAsync(2, Arg.Any<CancellationToken>()).Returns(trip);
        var editor = Create(repository, Substitute.For<IAppNavigator>());
        editor.LocalIdQuery = "1";
        editor.LocalIdQuery = "2";
        first.SetResult(new() { Id = 1, Name = "First", Note = "Private", StartTime = trip.StartTime });
        await editor.SaveCommand.ExecuteAsync(null);
        trip.Name.Should().Be("Second");
        trip.Note.Should().BeNull();
        await repository.Received(1).UpdateAsync(trip, Arg.Any<CancellationToken>());
    }

    /// <summary>Cancel cannot navigate away a second time while a trip is being saved.</summary>
    [Fact]
    public async Task Save_PendingCommitAndCancelOnlyPopOnce()
    {
        var repository = Substitute.For<IFishingTripLocalRepository>();
        var commit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.AddAsync(Arg.Any<FishingTripLocalEntity>(), Arg.Any<CancellationToken>()).Returns(commit.Task);
        var nav = Substitute.For<IAppNavigator>();
        var editor = Create(repository, nav);
        var pending = editor.SaveCommand.ExecuteAsync(null);
        await editor.CancelCommand.ExecuteAsync(null);
        commit.SetResult(1);
        await pending;
        await nav.Received(1).GoToAsync("..", Arg.Any<CancellationToken>());
    }

    private static AddEditFishingTripViewModel Create(
        IFishingTripLocalRepository repository,
        IAppNavigator navigator,
        IAppInteraction? interaction = null,
        IDeviceLocationService? location = null)
        => new(interaction ?? Substitute.For<IAppInteraction>(), navigator, new(repository),
            location ?? Substitute.For<IDeviceLocationService>(), Substitute.For<ILocationSearchApiClient>(),
            Substitute.For<ILogger<AddEditFishingTripViewModel>>());
}
