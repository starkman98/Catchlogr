using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Tests.Authentication;
using FluentAssertions;
using System.Net;

namespace Catchlogr.Mobile.Tests.Photos;

/// <summary>Checks private photo references download into the active account.</summary>
public sealed class PhotoApiClientTests
{
    /// <summary>Both API-relative references and uploaded absolute URLs identify the same private photo.</summary>
    [Theory]
    [InlineData("/api/photos/10000000-0000-0000-0000-000000000002")]
    [InlineData("http://10.0.2.2:15001/api/photos/10000000-0000-0000-0000-000000000002")]
    public async Task DownloadAsync_ProtectedReference_CachesExactBytes(string reference)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Catchlogr.PhotoTests", Guid.NewGuid().ToString("N"));
        var storage = new LocalDatabase(new() { RootDirectory = directory });
        byte[] bytes = [0xff, 0xd8, 0xff, 0x01];
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/api/photos/10000000-0000-0000-0000-000000000002");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            });
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var sut = new PhotoApiClient(client, storage);
        try
        {
            await storage.ActivateAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
            var path = await sut.DownloadAsync(reference, TestContext.Current.CancellationToken);
            path.Should().StartWith(Path.Combine(storage.ActiveAccountDirectory, "photos", "server"));
            (await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)).Should().Equal(bytes);
        }
        finally
        {
            await storage.CloseAsync(TestContext.Current.CancellationToken);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Two backends can issue the same account and photo IDs without sharing a cache file.</summary>
    [Fact]
    public async Task DownloadAsync_SameIdsOnDifferentBackends_StoresSeparateBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        var user = Guid.NewGuid();
        var photo = $"/api/photos/{Guid.NewGuid()}";
        async Task<string> DownloadAsync(string name, byte value)
        {
            var settings = new Core.Configuration.DatabaseSettings { RootDirectory = directory.FullName, FileName = name };
            var database = new LocalDatabase(settings);
            await database.ActivateAsync(user, ct);
            try
            {
                using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([value])
                }));
                using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
                return await new PhotoApiClient(client, database).DownloadAsync(photo, ct);
            }
            finally { await database.CloseAsync(ct); }
        }
        try
        {
            var local = await DownloadAsync("local.db3", 1);
            var dev = await DownloadAsync("dev.db3", 2);
            (await File.ReadAllBytesAsync(local, ct)).Should().Equal((byte)1);
            (await File.ReadAllBytesAsync(dev, ct)).Should().Equal((byte)2);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>An old GET cannot overwrite bytes downloaded after reopening the same user and backend.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadAsync_SameUserReopens_RejectsLatePhoto(bool pauseDuringCopy)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        var database = new LocalDatabase(new() { RootDirectory = directory.FullName });
        var user = Guid.NewGuid();
        var url = $"/api/photos/{Guid.NewGuid()}";
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PauseAsync(CancellationToken token)
        {
            paused.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        }

        using var handler = new StubHttpMessageHandler(async (_, token) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (paused.Task.IsCompleted)
                response.Content = new ByteArrayContent([2, 3]);
            else if (pauseDuringCopy)
                response.Content = new StreamContent(new PausedPhotoStream(PauseAsync));
            else
            {
                await PauseAsync(token);
                response.Content = new ByteArrayContent([1]);
            }
            return response;
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var photos = new PhotoApiClient(client, database);
        try
        {
            await database.ActivateAsync(user, ct);
            var late = photos.DownloadAsync(url, ct);
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            await database.CloseAsync(ct);
            await database.ActivateAsync(user, ct);
            var current = await photos.DownloadAsync(url, ct);
            release.TrySetResult();
            var error = await Record.ExceptionAsync(() => late);
            (await File.ReadAllBytesAsync(current, ct)).Should().Equal((byte)2, (byte)3);
            error.Should().BeAssignableTo<OperationCanceledException>();
            Directory.GetFiles(Path.GetDirectoryName(current)!).Should().ContainSingle().Which.Should().Be(current);
        }
        finally
        {
            release.TrySetResult();
            await database.CloseAsync(ct);
            directory.Delete(recursive: true);
        }
    }
}
