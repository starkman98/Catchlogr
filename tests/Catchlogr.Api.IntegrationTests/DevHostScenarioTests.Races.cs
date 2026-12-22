using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.DevHost;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Catchlogr.Api.IntegrationTests;

public sealed partial class DevHostScenarioTests
{
    /// <summary>Changes committed during a request survive its reply, download and restart.</summary>
    [Theory]
    [InlineData(true, "POST", false)]
    [InlineData(true, "POST", true)]
    [InlineData(true, "PUT", false)]
    [InlineData(true, "PUT", true)]
    [InlineData(true, "GET", false)]
    [InlineData(true, "GET", true)]
    [InlineData(false, "POST", false)]
    [InlineData(false, "POST", true)]
    [InlineData(false, "PUT", false)]
    [InlineData(false, "PUT", true)]
    [InlineData(false, "GET", false)]
    [InlineData(false, "GET", true)]
    public async Task InFlightReply_PreservesLocalIntent(bool trip, string method, bool delete)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "race@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var barrier = new ResponseBarrier();
        await using var session = CreatePausedSession(factory, barrier);
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var database = services.GetRequiredService<ILocalDatabase>();
        await database.ActivateAsync(user.Id, ct);
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var row = new SyncRaceRow(services, trip, ct);
        await row.AddAsync();
        if (method != "POST") await sync.SyncAsync(ct);
        if (method == "PUT") await row.EditAsync("Earlier");
        if (method == "GET") await database.Connection.ExecuteAsync("DELETE FROM SyncMetadataEntity");

        barrier.Arm(await row.TargetAsync(method));
        var running = sync.SyncAsync(ct);
        await barrier.Paused;
        try { await row.ChangeAsync(delete); }
        finally { barrier.Release(); }
        await running;
        await database.CloseAsync(ct);
        await database.ActivateAsync(user.Id, ct);
        await row.AssertPendingAsync(delete);
        await sync.SyncAsync(ct);
        await sync.SyncAsync(ct);
        await row.AssertReconciledAsync(delete);
    }

    /// <summary>A lost 201 followed by a failed pull and local deletion cannot restore the item.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteAfterLostReply_FindsCommittedKey(bool trip)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "lost-delete@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var lost = false;
        bool Interrupt(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith(trip ? "/fishing-trips" : "/catches", StringComparison.Ordinal))
                lost = true;
            return lost;
        }
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), Interrupt))));
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var database = services.GetRequiredService<ILocalDatabase>();
        await database.ActivateAsync(user.Id, ct);
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var row = new SyncRaceRow(services, trip, ct);
        await row.AddAsync();
        await sync.SyncAsync(ct);
        lost.Should().BeTrue();
        lost = false;
        await database.CloseAsync(ct);
        await database.ActivateAsync(user.Id, ct);
        await row.ChangeAsync(true);
        await sync.SyncAsync(ct);
        await sync.SyncAsync(ct);
        await row.AssertReconciledAsync(true);
    }

    private static DevHostSession CreatePausedSession(CatchlogrApiFactory factory, ResponseBarrier barrier)
        => DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() =>
                new LostCreateReplyHandler(factory.Server.CreateHandler(), _ => false, barrier))));

    /// <summary>A late pull and queued logout check cannot follow a new login to its database.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchAccount_DuringPull_FencesRefreshAndLogout(bool withPhoto)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string first = "first@example.com";
        const string second = "second@example.com";
        await RegisterConfirmedAsync(factory, client, first);
        await RegisterConfirmedAsync(factory, client, second);
        var barrier = new ResponseBarrier();
        await using var session = CreatePausedSession(factory, barrier);
        var services = session.Services;
        var auth = services.GetRequiredService<IAuthenticationService>();
        var database = services.GetRequiredService<ILocalDatabase>();
        await database.ActivateAsync((await auth.LoginAsync(first, Password, ct)).Id, ct);
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var id = await trips.AddAsync(new() { Name = "Private", StartTime = DateTime.UtcNow.AddDays(-1) }, ct);
        var photo = Path.Combine(database.ActiveAccountDirectory, "private.jpg");
        await File.WriteAllBytesAsync(photo, [0xff, 0xd8, 0xff, 0xd9], ct);
        await catches.AddAsync(new()
        {
            FishingTripLocalId = id, Species = "Pike", CaughtAt = DateTime.UtcNow.AddMinutes(-1),
            LocalPhotoPath = photo, IsPhotoUploadPending = true
        }, ct);
        if (withPhoto)
        {
            await services.GetRequiredService<ISyncOrchestrator>().SyncAsync(ct);
            var fish = (await catches.GetAllAsync(ct)).Should().ContainSingle().Subject;
            fish.PhotoUrl.Should().NotBeNullOrEmpty();
            await database.Connection.ExecuteAsync("DELETE FROM CatchLocalEntity");
            await database.Connection.ExecuteAsync("DELETE FROM SyncMetadataEntity");
            barrier.Arm($"GET {new Uri(new Uri("http://localhost/"), fish.PhotoUrl!).AbsolutePath}");
        }
        else barrier.Arm("GET /api/fishing-trips");
        var refresh = services.GetRequiredService<ISyncOrchestrator>().SyncAsync(ct);
        await barrier.Paused;
        var logout = services.GetRequiredService<ILogoutService>();
        var prepare = logout.PrepareAsync(ct);
        try
        {
            await logout.CompleteAsync(ct);
            await database.ActivateAsync((await auth.LoginAsync(second, Password, ct)).Id, ct);
            await trips.AddAsync(new() { Name = "Second", StartTime = DateTime.UtcNow.AddDays(-1) }, ct);
        }
        finally { barrier.Release(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepare);
        (await trips.GetDirtyAsync(ct)).Should().ContainSingle().Which.Name.Should().Be("Second");
        (await catches.GetAllAsync(ct)).Should().BeEmpty();
        (await database.Connection.Table<Sync.Entities.SyncMetadataEntity>().CountAsync()).Should().Be(0);
        Directory.Exists(Path.Combine(database.ActiveAccountDirectory, "photos")).Should().BeFalse();
        (await services.GetRequiredService<IFishingTripApiClient>().GetAllAsync(ct)).Should().BeEmpty();
    }

    /// <summary>A pending removal targets the attachment just committed, and logout waits for the refresh.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RemoveDuringPhotoUpload_LogoutReconcilesRemoval(bool saveAfterReply, bool loseReply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "photo-race@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var barrier = new ResponseBarrier();
        bool LosePhoto(HttpRequestMessage request)
            => loseReply && request.RequestUri!.AbsolutePath.EndsWith("/photos", StringComparison.Ordinal);
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), LosePhoto, barrier))));
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var database = services.GetRequiredService<ILocalDatabase>();
        await database.ActivateAsync(user.Id, ct);
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var start = DateTime.UtcNow.AddDays(-1);
        var id = await trips.AddAsync(new() { Name = "Private", StartTime = start }, ct);
        var photo = Path.Combine(database.ActiveAccountDirectory, "fish.jpg");
        await File.WriteAllBytesAsync(photo, [0xff, 0xd8, 0xff, 0xd9], ct);
        var fish = await catches.AddAsync(new()
        {
            FishingTripLocalId = id, Species = "Pike", CaughtAt = start.AddMinutes(1),
            LocalPhotoPath = photo, IsPhotoUploadPending = true
        }, ct);
        barrier.Arm("/photos");
        var refresh = services.GetRequiredService<ISyncOrchestrator>().SyncAsync(ct);
        await barrier.Paused;
        Task<LogoutPreparationResult> prepare;
        try
        {
            var edit = await catches.GetByIdAsync(fish, ct);
            edit!.LocalPhotoPath = null;
            edit.IsPhotoUploadPending = false;
            edit.Note = "Keep this";
            if (saveAfterReply)
            {
                barrier.Release();
                await refresh;
            }
            await catches.UpdateAsync(edit, ct);
            prepare = services.GetRequiredService<ILogoutService>().PrepareAsync(ct);
            if (!saveAfterReply) prepare.IsCompleted.Should().BeFalse();
        }
        finally { barrier.Release(); }
        await refresh;
        (await prepare).Status.Should().Be(LogoutPreparationStatus.Ready);
        var remote = (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct)).Should().ContainSingle().Subject;
        remote.PhotoUrl.Should().BeNull();
        remote.Note.Should().Be("Keep this");
        (await catches.GetByIdAsync(fish, ct))!.LocalPhotoPath.Should().BeNull();
        (await catches.GetDirtyAsync(ct)).Should().BeEmpty();
    }
}
