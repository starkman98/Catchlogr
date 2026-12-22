using Catchlogr.Domain.Entities;
using Catchlogr.Infrastructure.Persistence;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Mobile.DevHost;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static Catchlogr.Api.IntegrationTests.DevHostTestSetup;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Exercises trip transitions through authenticated HTTP and persistent SQLite.</summary>
public sealed class TripLifecycleTests
{
    /// <summary>A future plan survives POST, download and offline edits without closing the trip.</summary>
    [Fact]
    public async Task PlannedEndRoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        await using var session = CorrectionSession(factory, false, () => { });
        var services = session.Services;
        var user = await SignInAsync(factory, services, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var api = services.GetRequiredService<IFishingTripApiClient>();
        var plan = DateTime.UtcNow.Date.AddDays(1);
        var id = await trips.AddAsync(new() { Name = "Reeds", StartTime = plan.AddDays(-2), PlannedEndTime = plan }, ct);
        await sync.RefreshAsync(ct);
        var remote = (await api.GetAllAsync(ct)).Single();
        remote.PlannedEndTime.Should().Be(plan);
        remote.EndTime.Should().BeNull();
        remote.IsActive.Should().BeTrue();

        var revised = plan.AddHours(1);
        await api.UpdateAsync(remote.Id, new(remote.Name, null, null, null, null, null,
            remote.StartTime, null, null, true, revised), ct);
        await sync.RefreshAsync(ct);
        await db.CloseAsync(ct);
        await db.ActivateAsync(user, ct);
        var trip = (await trips.GetByIdAsync(id, ct))!;
        trip.PlannedEndTime.Should().Be(revised);
        trip.PlannedEndTime = null;
        await trips.UpdateAsync(trip, ct);
        await sync.RefreshAsync(ct);
        (await api.GetAllAsync(ct)).Should().ContainSingle(t =>
            t.PlannedEndTime == null && t.EndTime == null && t.IsActive == true);
    }

    private static async Task<Guid> SignInAsync(CatchlogrApiFactory factory, IServiceProvider services, CancellationToken ct)
    {
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        var email = $"outing-{Guid.NewGuid():N}@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        await services.GetRequiredService<ILocalDatabase>().ActivateAsync(user.Id, ct);
        return user.Id;
    }

    private static DevHostSession CorrectionSession(CatchlogrApiFactory factory, bool loseReply, Action onDrop)
    {
        var dropped = false;
        bool Interrupt(HttpRequestMessage request)
        {
            if (request.Method != HttpMethod.Put || dropped)
                return false;
            dropped = loseReply && request.RequestUri!.AbsolutePath.StartsWith("/api/fishing-trips/", StringComparison.Ordinal);
            if (dropped)
                onDrop();
            return dropped;
        }
        return DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), Interrupt))));
    }

    /// <summary>Full-tick equality must survive a PostgreSQL round trip and a lost widening reply.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndBoundaryCorrection(bool loseReply)
    {
        var ct = TestContext.Current.CancellationToken;
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        var dropped = false;
        await using var session = CorrectionSession(factory, loseReply, () => dropped = true);
        var services = session.Services;
        var userId = await SignInAsync(factory, services, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var day = DateTime.UtcNow.Date.AddDays(-1);
        var end = day.AddHours(11).AddTicks(1234567);
        var storedEnd = socket is null ? end : end.AddTicks(-7);
        var id = await trips.AddAsync(new() { Name = "History", StartTime = day.AddHours(8), EndTime = day.AddHours(9) }, ct);
        var key = await catches.AddAsync(new() { FishingTripLocalId = id, Species = "Pike", CaughtAt = day.AddHours(8.5) }, ct);
        await sync.RefreshAsync(ct);
        var trip = (await trips.GetByIdAsync(id, ct))!;
        var fish = (await catches.GetByIdAsync(key, ct))!;
        var fishId = Guid.Parse(fish.ServerId!);
        trip.EndTime = end;
        await trips.UpdateAsync(trip, ct);
        fish.CaughtAt = end;
        await catches.UpdateAsync(fish, ct);
        trip.StartTime = day.AddHours(10);
        await trips.UpdateAsync(trip, ct);
        await trips.AddAsync(new() { Name = "Next" }, ct);
        await sync.RefreshAsync(ct);
        dropped.Should().Be(loseReply);
        var api = services.GetRequiredService<IFishingTripApiClient>();
        (await api.GetAllAsync(ct)).Single().EndTime.Should().Be(storedEnd);
        await db.CloseAsync(ct);
        await db.ActivateAsync(userId, ct);
        await sync.RefreshAsync(ct);
        await sync.RefreshAsync(ct);
        await sync.RefreshAsync(ct);
        (await catches.GetDirtyAsync(ct)).Should().BeEmpty();
        (await trips.GetDirtyAsync(ct)).Should().BeEmpty();
        var rows = await api.GetAllAsync(ct);
        rows.Should().HaveCount(2).And.ContainSingle(t => t.IsActive == true && t.Name == "Next");
        var first = rows.Single(t => t.IsActive == false);
        first.StartTime.Should().Be(trip.StartTime);
        first.EndTime.Should().Be(storedEnd);
        (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct)).Should()
            .ContainSingle(c => c.Id == fishId && c.FishingTripId == first.Id && c.CaughtAt == storedEnd);
        (await catches.GetByTripIdAsync(id, ct)).Should()
            .ContainSingle(c => c.Id == key && c.ServerId == fish.ServerId && c.CaughtAt == end);
        (await trips.GetByIdAsync(id, ct))!.EndTime.Should().Be(end);
    }

    /// <summary>Moving a fish outside the old server window cannot block the next outing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineCorrections_WidenBeforeChildAndCloseAfterRestart(bool loseWidenReply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        var dropped = false;
        await using var session = CorrectionSession(factory, loseWidenReply, () => dropped = true);
        var services = session.Services;
        var userId = await SignInAsync(factory, services, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var day = DateTime.UtcNow.Date.AddDays(-1);
        var id = await trips.AddAsync(new() { Name = "First", StartTime = day.AddHours(10) }, ct);
        var key = await catches.AddAsync(new() { FishingTripLocalId = id, Species = "Pike", CaughtAt = day.AddHours(11) }, ct);
        await sync.RefreshAsync(ct);
        var trip = (await trips.GetByIdAsync(id, ct))!;
        var fish = (await catches.GetByIdAsync(key, ct))!;
        var serverFish = Guid.Parse(fish.ServerId!);
        trip.StartTime = day.AddHours(8);
        await trips.UpdateAsync(trip, ct);
        fish.CaughtAt = day.AddHours(9);
        await catches.UpdateAsync(fish, ct);
        trip.EndTime = day.AddHours(9.5);
        trip.IsActive = false;
        await trips.UpdateAsync(trip, ct);
        await trips.AddAsync(new() { Name = "Next" }, ct);
        await db.CloseAsync(ct);
        await db.ActivateAsync(userId, ct);
        await sync.RefreshAsync(ct);
        dropped.Should().Be(loseWidenReply);
        var api = services.GetRequiredService<IFishingTripApiClient>();
        var intermediate = (await api.GetAllAsync(ct)).Single();
        intermediate.StartTime.Should().Be(trip.StartTime);
        intermediate.EndTime.Should().BeNull();
        (await trips.GetByIdAsync(id, ct))!.EndTime.Should().Be(trip.EndTime);
        (await catches.GetByIdAsync(key, ct))!.IsDirty.Should().Be(loseWidenReply);
        await db.CloseAsync(ct);
        await db.ActivateAsync(userId, ct);
        await sync.RefreshAsync(ct);
        await sync.RefreshAsync(ct);
        (await catches.GetDirtyAsync(ct)).Should().BeEmpty();
        (await trips.GetDirtyAsync(ct)).Should().BeEmpty();
        var rows = await api.GetAllAsync(ct);
        rows.Should().HaveCount(2).And.ContainSingle(t => t.IsActive == true && t.Name == "Next");
        var first = rows.Single(t => t.IsActive == false);
        first.StartTime.Should().Be(trip.StartTime);
        first.EndTime.Should().Be(trip.EndTime);
        (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct)).Should()
            .ContainSingle(c => c.Id == serverFish && c.FishingTripId == first.Id && c.CaughtAt == fish.CaughtAt);
        (await catches.GetByTripIdAsync(id, ct)).Should().ContainSingle(c => c.Id == key && c.ServerId == fish.ServerId);
    }

    /// <summary>Review can stop between decisions and resume with the original child and parent IDs.</summary>
    [Fact]
    public async Task LegacyDownload_ResolveAcrossRestartThenRepeat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await using var session = CreateSession(factory, new());
        var services = session.Services;
        var userId = await SignInAsync(factory, services, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var api = services.GetRequiredService<IFishingTripApiClient>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var start = DateTime.UtcNow.AddDays(-1);
        var first = new FishingTrip { UserId = userId, Name = "A", StartTime = start };
        var second = new FishingTrip { UserId = userId, Name = "B", StartTime = start };
        var fish = new Catch { TripId = first.Id, Species = "Pike", CaughtAt = start.AddMinutes(5) };
        using (var scope = factory.Services.CreateScope())
        {
            var server = scope.ServiceProvider.GetRequiredService<CatchlogrDbContext>();
            server.AddRange(first, second, fish);
            await server.SaveChangesAsync(ct);
        }

        var conflict = await Assert.ThrowsAsync<HttpRequestException>(() =>
            api.CreateAsync(new("Third", null, null, null, null, null, start, null, null), ct));
        conflict.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        var invalid = await Assert.ThrowsAsync<HttpRequestException>(() =>
            api.UpdateAsync(first.Id, new("A", null, null, null, null, null, start, start.AddMinutes(1), null), ct));
        invalid.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);

        await sync.RefreshAsync(ct);
        var details = services.GetRequiredService<FishingTripDetailsViewModel>();
        details.TripLocalIdQuery = (await trips.GetByServerIdAsync(first.Id, ct))!.Id.ToString();
        await details.EndUnknownCommand.ExecuteAsync(null);
        await db.CloseAsync(ct);
        await db.ActivateAsync(userId, ct);
        details.TripLocalIdQuery = (await trips.GetByServerIdAsync(second.Id, ct))!.Id.ToString();
        await details.KeepActiveCommand.ExecuteAsync(null);
        await sync.RefreshAsync(ct);
        await sync.RefreshAsync(ct);
        var saved = await api.GetAllAsync(ct);
        saved.Should().HaveCount(2).And.ContainSingle(t => t.Id == second.Id && t.IsActive == true);
        saved.Should().ContainSingle(t => t.Id == first.Id && t.IsActive == false && t.EndTime == null);
        var local = (await trips.GetByServerIdAsync(first.Id, ct))!;
        (await services.GetRequiredService<ICatchLocalRepository>().GetByTripIdAsync(local.Id, ct))
            .Should().ContainSingle(c => c.ServerId == fish.Id.ToString());
    }

    /// <summary>A previously unseen server start stays accessible for resolution after HTTP 409.</summary>
    [Fact]
    public async Task CompetingStart_ReviewThenRefreshPreservesBothRows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await using var session = CreateSession(factory, new());
        var services = session.Services;
        await SignInAsync(factory, services, ct);
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var api = services.GetRequiredService<IFishingTripApiClient>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var remote = await api.CreateAsync(new("Server", null, null, null, null, null,
            DateTime.UtcNow.AddDays(-1), null, "Private"), ct);
        await trips.AddAsync(new() { Name = "Local" }, ct);
        await sync.RefreshAsync(ct);
        var history = await trips.GetAllAsync(ct);
        history.Should().HaveCount(2).And.ContainSingle(t => t.IsActive == true && t.IsDirty);
        var pending = history.Single(t => t.ServerId == remote!.Id.ToString());
        pending.IsActive.Should().BeNull();
        pending.IsActive = false;
        await trips.UpdateAsync(pending, ct);
        await sync.RefreshAsync(ct);
        await sync.RefreshAsync(ct);
        (await trips.GetDirtyAsync(ct)).Should().BeEmpty();
        var saved = await api.GetAllAsync(ct);
        saved.Should().HaveCount(2).And.ContainSingle(t => t.IsActive == true && t.Name == "Local");
        saved.Single(t => t.IsActive == false).Note.Should().Be("Private");
    }

    /// <summary>A replay may return the old active record before a pending closure is uploaded.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfflineClosureAfterLostReply_PrecedesNextStart(bool known)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        var offline = true;
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(),
                request => offline && request.RequestUri!.AbsolutePath.Contains("/fishing-trips")))));
        var services = session.Services;
        var userId = await SignInAsync(factory, services, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var api = services.GetRequiredService<IFishingTripApiClient>();
        await services.GetRequiredService<AddEditFishingTripViewModel>().SaveCommand.ExecuteAsync(null);
        await sync.RefreshAsync(ct);
        var first = (await trips.GetAllAsync(ct)).Single();
        first.ServerId.Should().BeNull();
        await Assert.ThrowsAsync<TripValidationException>(() => trips.AddAsync(new() { Name = "Duplicate" }, ct));
        var details = services.GetRequiredService<FishingTripDetailsViewModel>();
        details.TripLocalIdQuery = first.Id.ToString();
        await details.LoadAsync(ct);
        await (known ? details.EndTripCommand : details.EndUnknownCommand).ExecuteAsync(null);
        await trips.AddAsync(new() { Name = "Next" }, ct);
        await db.CloseAsync(ct);
        await db.ActivateAsync(userId, ct);
        offline = false;
        await sync.RefreshAsync(ct);
        (await api.GetAllAsync(ct)).Should().ContainSingle();
        await sync.RefreshAsync(ct);
        await sync.RefreshAsync(ct);
        (await trips.GetDirtyAsync(ct)).Should().BeEmpty();
        var history = await trips.GetAllAsync(ct);
        history.Should().HaveCount(2).And.OnlyContain(t => t.CatchCount == 0);
        var saved = await api.GetAllAsync(ct);
        saved.Should().HaveCount(2).And.ContainSingle(t => t.IsActive == true && t.Name == "Next");
        saved.Single(t => t.IsActive == false).EndTime.HasValue.Should().Be(known);
    }
}
