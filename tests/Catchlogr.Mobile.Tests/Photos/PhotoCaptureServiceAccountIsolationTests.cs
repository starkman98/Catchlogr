using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Photos;
using FluentAssertions;
using NSubstitute;

namespace Catchlogr.Mobile.Tests.Photos;

/// <summary>Tests account boundaries for private locally captured photos.</summary>
public sealed class PhotoCaptureServiceAccountIsolationTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        "Catchlogr.Mobile.Tests",
        Guid.NewGuid().ToString("N"));

    /// <summary>Deletes temporary photo files created by a test.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
            Directory.Delete(_rootDirectory, recursive: true);
    }

    /// <summary>Verifies that a photo belonging to the active account can be deleted.</summary>
    [Fact]
    public async Task DeleteAsync_ActiveAccountPhoto_DeletesFile()
    {
        var accountDirectory = Path.Combine(_rootDirectory, "first-account");
        var photoDirectory = Path.Combine(accountDirectory, "photos");
        Directory.CreateDirectory(photoDirectory);
        var photoPath = Path.Combine(photoDirectory, "catch.jpg");
        await File.WriteAllBytesAsync(
            photoPath,
            [1, 2, 3],
            TestContext.Current.CancellationToken);
        var sut = CreateService(accountDirectory);

        await sut.DeleteAsync(
            photoPath,
            TestContext.Current.CancellationToken);

        File.Exists(photoPath).Should().BeFalse();
    }

    /// <summary>Verifies that the active account cannot delete another account's photo.</summary>
    [Fact]
    public async Task DeleteAsync_OtherAccountPhoto_ThrowsAndPreservesFile()
    {
        var activeAccountDirectory = Path.Combine(_rootDirectory, "first-account");
        var otherPhotoDirectory = Path.Combine(
            _rootDirectory,
            "second-account",
            "photos");
        Directory.CreateDirectory(activeAccountDirectory);
        Directory.CreateDirectory(otherPhotoDirectory);
        var otherPhotoPath = Path.Combine(otherPhotoDirectory, "catch.jpg");
        await File.WriteAllBytesAsync(
            otherPhotoPath,
            [1, 2, 3],
            TestContext.Current.CancellationToken);
        var sut = CreateService(activeAccountDirectory);

        var action = () => sut.DeleteAsync(
            otherPhotoPath,
            TestContext.Current.CancellationToken);

        await action.Should().ThrowAsync<InvalidOperationException>();
        File.Exists(otherPhotoPath).Should().BeTrue();
    }

    /// <summary>Captured bytes are copied into the active account with a normalized extension.</summary>
    [Fact]
    public async Task CaptureAsync_HostPhoto_CopiesIntoActiveAccount()
    {
        var accountDirectory = Path.Combine(_rootDirectory, "first-account");
        var accountStorage = Substitute.For<IAccountStorageContext>();
        accountStorage.ActiveAccountDirectory.Returns(accountDirectory);
        accountStorage.PhotoCache.Returns(new AccountPhotoCache(accountDirectory, "test.db3"));
        var photo = Substitute.For<ICapturedPhoto>();
        photo.FileName.Returns("camera.JPEG");
        photo.OpenReadAsync().Returns(new MemoryStream([1, 2, 3]));
        var picker = Substitute.For<IPhotoPicker>();
        picker.IsCaptureSupported.Returns(true);
        picker.CapturePhotoAsync().Returns(photo);
        var sut = new PhotoCaptureService(picker, accountStorage);

        var path = await sut.CaptureAsync(TestContext.Current.CancellationToken);

        Path.GetDirectoryName(path).Should().Be(Path.Combine(accountDirectory, "photos"));
        Path.GetExtension(path).Should().Be(".jpg");
        (await File.ReadAllBytesAsync(path!, TestContext.Current.CancellationToken)).Should().Equal(1, 2, 3);
    }

    /// <summary>A pending camera request cannot publish into a later activation.</summary>
    [Theory]
    [InlineData("switch")]
    [InlineData("reopen")]
    [InlineData("copy")]
    public async Task Camera_SwitchDuringCaptureDiscardsFile(string stage)
    {
        var ct = TestContext.Current.CancellationToken;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task PauseAsync()
        {
            paused.SetResult();
            return release.Task.WaitAsync(ct);
        }
        var copying = stage == "copy";
        var db = new LocalDatabase(new() { RootDirectory = _rootDirectory });
        try
        {
            await db.ActivateAsync(Guid.NewGuid(), ct);
            var user = db.ActiveUserId!.Value;
            var picker = Substitute.For<IPhotoPicker>();
            picker.IsCaptureSupported.Returns(true);
            var photo = Substitute.For<ICapturedPhoto>();
            photo.FileName.Returns("camera.jpg");
            photo.OpenReadAsync().Returns(copying ? new PausedPhotoStream(_ => PauseAsync()) : new MemoryStream([1, 2, 3]));
            picker.CapturePhotoAsync().Returns(async _ =>
            {
                if (!copying) await PauseAsync();
                return (ICapturedPhoto?)photo;
            });
            var pending = new PhotoCaptureService(picker, db).CaptureAsync(ct);
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await db.CloseAsync(ct);
            await db.ActivateAsync(stage == "reopen" ? user : Guid.NewGuid(), ct);
            release.SetResult();
            (await pending).Should().BeNull();
        }
        finally
        {
            await db.CloseAsync(ct);
        }
        new DirectoryInfo(_rootDirectory).GetFiles("*.jpg", SearchOption.AllDirectories).Should().BeEmpty();
        new DirectoryInfo(_rootDirectory).GetFiles("*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
    }

    /// <summary>Cancelling the host picker does not create account files.</summary>
    [Fact]
    public async Task CaptureAsync_CancelledPicker_DoesNotCreateFiles()
    {
        var picker = Substitute.For<IPhotoPicker>();
        picker.IsCaptureSupported.Returns(true);
        picker.CapturePhotoAsync().Returns((ICapturedPhoto?)null);
        var sut = new PhotoCaptureService(picker, Substitute.For<IAccountStorageContext>());

        (await sut.CaptureAsync(TestContext.Current.CancellationToken)).Should().BeNull();
        Directory.Exists(_rootDirectory).Should().BeFalse();
    }

    private static PhotoCaptureService CreateService(
        string activeAccountDirectory)
    {
        var accountStorage = Substitute.For<IAccountStorageContext>();
        accountStorage.ActiveAccountDirectory.Returns(activeAccountDirectory);

        return new PhotoCaptureService(
            Substitute.For<IPhotoPicker>(),
            accountStorage);
    }
}
