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
    /// <summary>Review can stop between decisions and resume with the original child and parent IDs.</summary>
    [Fact]
    public async Task LegacyDownload_ResolveAcrossRestartThenRepeat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "review@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        await using var session = CreateSession(factory, new());
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        await db.ActivateAsync(user.Id, ct);
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var api = services.GetRequiredService<IFishingTripApiClient>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var start = DateTime.UtcNow.AddDays(-1);
        var first = new FishingTrip { UserId = user.Id, Name = "A", StartTime = start };
        var second = new FishingTrip { UserId = user.Id, Name = "B", StartTime = start };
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
        await db.ActivateAsync(user.Id, ct);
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
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "conflict@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        await using var session = CreateSession(factory, new());
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        await services.GetRequiredService<ILocalDatabase>().ActivateAsync(user.Id, ct);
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
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "outing@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var offline = true;
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(),
                request => offline && request.RequestUri!.AbsolutePath.Contains("/fishing-trips")))));
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        await db.ActivateAsync(user.Id, ct);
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
        await details.LoadAsync();
        await (known ? details.EndTripCommand : details.EndUnknownCommand).ExecuteAsync(null);
        await trips.AddAsync(new() { Name = "Next" }, ct);
        await db.CloseAsync(ct);
        await db.ActivateAsync(user.Id, ct);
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
