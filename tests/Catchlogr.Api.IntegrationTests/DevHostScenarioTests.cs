using System.Net;
using System.Net.Http.Json;
using Catchlogr.Contracts.AuthenticationDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.DevHost;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Exercises the composed DevHost against the real authenticated API with temporary SQLite.</summary>
public sealed partial class DevHostScenarioTests
{
    private const string Password = "reeds beside quiet water";

    /// <summary>Separate runs create owned trips, clear secrets, remove local files, and keep remote trips isolated.</summary>
    [Fact]
    public async Task Run_ConfirmedAccounts_SyncsTripsAndCleansEachLocalSession()
    {
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(TestContext.Current.CancellationToken);
        using var client = factory.CreateClient();
        foreach (var email in new[] { "first-devhost@example.com", "second-devhost@example.com" })
        {
            await RegisterConfirmedAsync(factory, client, email);
            var options = new DevHostOptions { TripName = "DevHost scenario" };
            var session = CreateSession(factory, options);
            var tokens = session.Services.GetRequiredService<ITokenStore>();
            string? accountDirectory = null;
            try
            {
                var serverId = await DevHostScenario.RunAsync(session, options, email, Password, TestContext.Current.CancellationToken);
                serverId.Should().NotBeEmpty();
                var trips = await session.Services.GetRequiredService<IFishingTripApiClient>()
                    .GetAllAsync(TestContext.Current.CancellationToken);
                trips.Should().ContainSingle(trip => trip.Id == serverId && trip.Name == options.TripName);
                var database = session.Services.GetRequiredService<ILocalDatabase>();
                accountDirectory = database.ActiveAccountDirectory;
                Directory.Exists(accountDirectory).Should().BeTrue();
                (await session.Services.GetRequiredService<IFishingTripLocalRepository>()
                    .GetDirtyAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
            }
            finally { await session.DisposeAsync(); }
            Directory.Exists(accountDirectory).Should().BeFalse();
            (await tokens.GetAccessTokenAsync()).Should().BeNull();
            (await tokens.GetRefreshTokenAsync()).Should().BeNull();
            (await tokens.GetCurrentUserIdAsync()).Should().BeNull();
        }
    }

    /// <summary>A swallowed sync upload failure is detected rather than reported as a successful smoke test.</summary>
    [Fact]
    public async Task Run_UploadUnavailable_RejectsSuccessAndCleansLocalState()
    {
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(TestContext.Current.CancellationToken);
        using var client = factory.CreateClient();
        const string email = "upload-devhost@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var options = new DevHostOptions();
        var session = CreateSession(factory, options, rejectUpload: true);
        var database = session.Services.GetRequiredService<ILocalDatabase>();
        var tokens = session.Services.GetRequiredService<ITokenStore>();
        string? directory = null;
        try
        {
            var action = () => DevHostScenario.RunAsync(session, options, email, Password, TestContext.Current.CancellationToken);
            await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("Sync did not upload*");
            directory = database.ActiveAccountDirectory;
            (await session.Services.GetRequiredService<IFishingTripLocalRepository>()
                .GetDirtyAsync(TestContext.Current.CancellationToken)).Should().ContainSingle();
        }
        finally { await session.DisposeAsync(); }
        Directory.Exists(directory).Should().BeFalse();
        database.ActiveUserId.Should().BeNull();
        (await tokens.GetAccessTokenAsync()).Should().BeNull();
    }

    /// <summary>Rejected credentials never activate account storage or leave a token.</summary>
    [Fact]
    public async Task Run_InvalidLogin_DoesNotActivateStorage()
    {
        using var factory = new CatchlogrApiFactory();
        await factory.InitializeAsync(TestContext.Current.CancellationToken);
        var options = new DevHostOptions();
        await using var session = CreateSession(factory, options);
        var action = () => DevHostScenario.RunAsync(session, options, "missing@example.com", Password, TestContext.Current.CancellationToken);

        await action.Should().ThrowAsync<HttpRequestException>();

        session.Services.GetRequiredService<ILocalDatabase>().ActiveUserId.Should().BeNull();
        (await session.Services.GetRequiredService<ITokenStore>().GetAccessTokenAsync()).Should().BeNull();
    }

    /// <summary>Cancellation during upload never reports success and still permits complete local cleanup.</summary>
    [Fact]
    public async Task Run_CancelledDuringUpload_CleansActiveSession()
    {
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(TestContext.Current.CancellationToken);
        using var client = factory.CreateClient();
        const string email = "cancel-devhost@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var options = new DevHostOptions();
        var session = DevHostSession.Create(options, services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new CancelTripUploadHandler(factory.Server.CreateHandler(), cancellation))));
        var database = session.Services.GetRequiredService<ILocalDatabase>();
        var tokens = session.Services.GetRequiredService<ITokenStore>();
        string? directory = null;
        try
        {
            var action = () => DevHostScenario.RunAsync(session, options, email, Password, cancellation.Token);
            await action.Should().ThrowAsync<OperationCanceledException>();
            cancellation.IsCancellationRequested.Should().BeTrue();
            directory = database.ActiveAccountDirectory;
        }
        finally { await session.DisposeAsync(); }
        Directory.Exists(directory).Should().BeFalse();
        database.ActiveUserId.Should().BeNull();
        (await tokens.GetAccessTokenAsync()).Should().BeNull();
    }

    /// <summary>Reopen SQLite after each lost reply and recover the same trip, fish and private photo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostCreateReplies_ReconcileBeforeOrAfterDownload(bool downloadFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "lost@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var remaining = new Queue<string>(["/fishing-trips", "/catches"]);
        var blockDownload = false;
        bool Interrupt(HttpRequestMessage request)
        {
            if (request.Method == HttpMethod.Get)
                return blockDownload;
            if (request.Method != HttpMethod.Post || !remaining.TryPeek(out var suffix))
                return false;
            if (!request.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            remaining.Dequeue();
            blockDownload = !downloadFirst;
            return true;
        }

        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), Interrupt))));
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var database = services.GetRequiredService<ILocalDatabase>();
        await database.ActivateAsync(user.Id, ct);
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var start = new DateTime(2025, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        var id = await trips.AddAsync(new() { Name = "Lake", StartTime = start }, ct);
        var photo = Path.Combine(database.ActiveAccountDirectory, "fish.jpg");
        await File.WriteAllBytesAsync(photo, [0xff, 0xd8, 0xff, 0xd9], ct);
        var fishId = await catches.AddAsync(new()
        {
            FishingTripLocalId = id, Species = "Pike", CaughtAt = start.AddHours(1),
            LocalPhotoPath = photo, IsPhotoUploadPending = true
        }, ct);

        do
        {
            var before = remaining.Count;
            await sync.SyncAsync(ct);
            remaining.Count.Should().BeLessThan(before);
            await database.CloseAsync(ct);
            await database.ActivateAsync(user.Id, ct);
            (await trips.GetAllAsync(ct)).Should().ContainSingle().Which.Id.Should().Be(id);
            var pending = (await catches.GetByTripIdAsync(id, ct)).Should().ContainSingle().Subject;
            pending.Id.Should().Be(fishId);
            pending.LocalPhotoPath.Should().Be(photo);
            pending.IsPhotoUploadPending.Should().BeTrue();
            if (!downloadFirst)
            {
                if (remaining.Count == 1)
                {
                    var trip = await trips.GetByIdAsync(id, ct);
                    trip!.Name = "Edited lake";
                    await trips.UpdateAsync(trip, ct);
                }
                else
                {
                    pending.Note = "Edited fish";
                    await catches.UpdateAsync(pending, ct);
                }
            }
            blockDownload = false;
        } while (remaining.Count > 0);

        await sync.SyncAsync(ct);
        await sync.SyncAsync(ct);
        var remote = (await services.GetRequiredService<IFishingTripApiClient>().GetAllAsync(ct)).Should().ContainSingle().Subject;
        var fish = (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct)).Should().ContainSingle().Subject;
        remote.Name.Should().Be(downloadFirst ? "Lake" : "Edited lake");
        fish.Note.Should().Be(downloadFirst ? null : "Edited fish");
        fish.FishingTripId.Should().Be(remote.Id);
        fish.PhotoUrl.Should().NotBeNullOrEmpty();
        (await trips.GetByIdAsync(id, ct))!.ServerId.Should().Be(remote.Id.ToString());
        (await catches.GetByTripIdAsync(id, ct)).Should().ContainSingle().Which.ServerId.Should().Be(fish.Id.ToString());
        (await catches.GetDirtyAsync(ct)).Should().BeEmpty();
    }

    /// <summary>Two separate saves of identical fish survive restart and repeated synchronization.</summary>
    [Fact]
    public async Task IdenticalFish_KeepBothLocalAndServerIdentities()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "pair@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var options = new DevHostOptions();
        await using var session = CreateSession(factory, options);
        var serverId = await DevHostScenario.RunAsync(session, options, email, Password, ct);
        var services = session.Services;
        var database = services.GetRequiredService<ILocalDatabase>();
        var user = database.ActiveUserId!.Value;
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>().GetByServerIdAsync(serverId, ct);
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var time = trip!.StartTime.AddMinutes(1);
        for (var i = 0; i < 2; i++)
            await catches.AddAsync(new() { Species = "Pike", FishingTripLocalId = trip.Id, CaughtAt = time }, ct);
        var pending = await catches.GetByTripIdAsync(trip.Id, ct);
        pending.Select(c => c.ClientCreateId).Should().NotContainNulls().And.OnlyHaveUniqueItems();

        await database.CloseAsync(ct);
        await database.ActivateAsync(user, ct);
        await sync.SyncAsync(ct);
        await sync.SyncAsync(ct);

        var remote = await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct);
        remote.Should().HaveCount(2).And.OnlyContain(c => c.FishingTripId == serverId);
        remote.Select(c => c.ClientCreateId).Should().BeEquivalentTo(pending.Select(c => c.ClientCreateId));
        var local = await catches.GetByTripIdAsync(trip.Id, ct);
        local.Select(c => c.Id).Should().BeEquivalentTo(pending.Select(c => c.Id));
        local.Select(c => c.ServerId).Should().BeEquivalentTo(remote.Select(c => c.Id.ToString()));
    }

    private static DevHostSession CreateSession(CatchlogrApiFactory factory, DevHostOptions options, bool rejectUpload = false)
        => DevHostSession.Create(options, services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => rejectUpload
                ? new RejectTripUploadHandler(factory.Server.CreateHandler())
                : factory.Server.CreateHandler())));

    private static async Task RegisterConfirmedAsync(CatchlogrApiFactory factory, HttpClient client, string email)
    {
        using var registration = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, Password), TestContext.Current.CancellationToken);
        registration.EnsureSuccessStatusCode();
        var link = factory.EmailSender.ConfirmationLinks.Last();
        using var confirmation = await client.GetAsync(new Uri(WebUtility.HtmlDecode(link)).PathAndQuery,
            TestContext.Current.CancellationToken);
        confirmation.EnsureSuccessStatusCode();
    }

}
