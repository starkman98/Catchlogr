using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.DevHost;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static Catchlogr.Api.IntegrationTests.DevHostTestSetup;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Exercise the authenticated catch API and SQLite in both directions.</summary>
public sealed class SpeciesSyncTests
{
    private const string Pike = "urn:lsid:dyntaxa.se:Taxon:206139";
    private const string Perch = "urn:lsid:dyntaxa.se:Taxon:206198";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _email = $"species-{Guid.NewGuid():N}@example.com";
    private bool _offline;
    private bool _dropped;

    private bool LoseCreate(HttpRequestMessage request)
    {
        if (_dropped)
            return _offline;
        if (request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/catches", StringComparison.Ordinal))
            _dropped = _offline = true;
        return _offline;
    }

    private async Task<Guid> LoginAsync(IServiceProvider services)
    {
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(_email, Password, _ct);
        await services.GetRequiredService<ILocalDatabase>().ActivateAsync(user.Id, _ct);
        return user.Id;
    }

    /// <summary>A replay links the first POST while the newer identification still needs a PUT.</summary>
    [Fact]
    public async Task LostCreate_RestartAndCorrect_PreservesIdentityAndExactTime()
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), LoseCreate))));
        var services = session.Services;
        var user = await LoginAsync(services);
        var db = services.GetRequiredService<ILocalDatabase>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var api = services.GetRequiredService<ICatchApiClient>();
        var instant = DateTime.UtcNow.Date.AddDays(-1).AddTicks(1234567);
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>()
            .AddAsync(new() { Name = "Lake", StartTime = instant.AddHours(-1) }, _ct);
        var id = await catches.AddAsync(new()
        {
            FishingTripLocalId = trip, Species = "gädda", SpeciesId = Pike,
            OriginalSpecies = "  old label  ", CaughtAt = instant
        }, _ct);
        await sync.SyncAsync(_ct);
        _offline.Should().BeTrue();
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        _offline = false;
        var first = (await api.GetAllAsync(_ct)).Single();
        first.SpeciesId.Should().Be(Pike);
        var edit = (await catches.GetByIdAsync(id, _ct))!;
        edit.SpeciesId = Perch;
        edit.Species = "abborre";
        await catches.UpdateAsync(edit, _ct);
        await sync.SyncAsync(_ct);
        await sync.SyncAsync(_ct);
        (await catches.GetDirtyAsync(_ct)).Should().BeEmpty();
        (await catches.GetByIdAsync(id, _ct))!.CaughtAt.Should().Be(instant);
        var updated = (await api.GetAllAsync(_ct)).Single();
        updated.Id.Should().Be(first.Id);
        updated.SpeciesId.Should().Be(Perch);
        updated.OriginalSpecies.Should().Be("  old label  ");
        updated.CaughtAt.Should().Be(socket is null ? instant : instant.AddTicks(-7));
        await VerifyDownloadsAsync(factory, services, id);
    }

    private async Task VerifyDownloadsAsync(CatchlogrApiFactory factory, IServiceProvider original, int id)
    {
        await using var fresh = CreateSession(factory, new());
        await LoginAsync(fresh.Services);
        var sync = fresh.Services.GetRequiredService<ISyncOrchestrator>();
        await sync.SyncAsync(_ct);
        var catches = fresh.Services.GetRequiredService<ICatchLocalRepository>();
        var downloaded = (await catches.GetAllAsync(_ct)).Single();
        downloaded.SpeciesId.Should().Be(Perch);
        downloaded.OriginalSpecies.Should().Be("  old label  ");
        downloaded.SpeciesId = Pike;
        downloaded.Species = "gädda";
        await catches.UpdateAsync(downloaded, _ct);
        await sync.SyncAsync(_ct);
        await original.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        var refreshed = (await original.GetRequiredService<ICatchLocalRepository>().GetByIdAsync(id, _ct))!;
        refreshed.SpeciesId.Should().Be(Pike);
        refreshed.OriginalSpecies.Should().Be("  old label  ");
    }
}
