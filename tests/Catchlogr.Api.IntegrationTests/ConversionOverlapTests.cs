using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Domain.Interfaces;
using Catchlogr.Infrastructure.Repositories;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.DevHost;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Run the authenticated PUT race with real SQLite and foreground retries.</summary>
public sealed class ConversionOverlapTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Guid _source = Guid.NewGuid();
    private const string Pike = "urn:lsid:dyntaxa.se:Taxon:206139";

    private async Task PauseAsync(int count, CancellationToken ct)
    {
        if (count == 1)
        {
            _first.TrySetResult();
            await _second.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        else
        {
            _second.TrySetResult();
            await _committed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    /// <summary>The first PUT outlives its caller. The newer PUT conflicts and must recover without a manual retry.</summary>
    [Fact]
    public async Task Tally_OverlappingConversionsRetryAutomatically()
    {
        using var factory = new CatchlogrApiFactory(postgresSocket: Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET"));
        await factory.InitializeAsync(_ct);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddScoped<TallyRepository>();
            services.AddScoped<ITallyRepository>(sp => new OverlappingTallyRepository(sp.GetRequiredService<TallyRepository>(), PauseAsync));
        }));
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(host.Server.CreateHandler)));
        var services = session.Services;
        var key = await PrepareAsync(services);
        var store = services.GetRequiredService<ITallyStore>();
        var api = services.GetRequiredService<ITallyApi>();
        var parent = (await api.ListAsync(_ct)).Single().TripId;
        await AttachAsync(services, key);
        var row = (await store.PendingAsync(_ct)).Single();
        // Send the original PUT independently so its eventual reply never reaches SQLite.
        var late = api.SaveAsync(row.ToRequest(parent) with { Details = row.Drafts() }, _ct);
        await _first.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await AttachAsync(services, key);
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var conflict = sync.RefreshAsync(_ct);
        await late;
        _committed.SetResult();
        await conflict;
        (await store.PendingAsync(_ct)).Should().ContainSingle();
        (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(_ct)).Should().ContainSingle();
        await RetryAsync(services);
        var remote = (await api.ListAsync(_ct)).Single();
        QuickFish.Remaining(remote.Taps!).Should().BeEmpty();
        var saved = await services.GetRequiredService<ICatchApiClient>().GetAllAsync(_ct);
        saved.Should().HaveCount(2).And.OnlyHaveUniqueItems(c => c.ClientCreateId);
        saved.Should().OnlyContain(c => c.CaughtAt == null && c.Timing!.Precision == QuickBatch.Unknown);
        (await services.GetRequiredService<IFishingTripLocalRepository>().GetAllAsync(_ct)).Single().CatchCount.Should().Be(2);
    }

    private async Task<TallyKey> PrepareAsync(IServiceProvider services)
    {
        var email = $"overlap-{Guid.NewGuid():N}@example.com";
        var auth = services.GetRequiredService<IAuthenticationService>();
        await auth.RegisterAsync(email, DevHostTestSetup.Password, _ct);
        var user = await auth.LoginAsync(email, DevHostTestSetup.Password, _ct);
        var db = services.GetRequiredService<ILocalDatabase>();
        await db.ActivateAsync(user.Id, _ct);
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>()
            .AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        var store = services.GetRequiredService<ITallyStore>();
        var key = new TallyKey(trip, Pike, null);
        await store.SetAsync(db.Connection, key, true, _ct);
        await store.TapAsync(db.Connection, key, new(_source, null, new(2, QuickBatch.Unknown)), _ct);
        await services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        return key;
    }

    private Task AttachAsync(IServiceProvider services, TallyKey key) =>
        services.GetRequiredService<ITallyStore>().AttachAsync(services.GetRequiredService<ILocalDatabase>().Connection,
            key, new()
            {
                FishingTripLocalId = key.TripId, Species = "Pike", SpeciesId = Pike, ClientCreateId = Guid.NewGuid(),
                DetailOf = _source, CaughtAt = null, TimingJson = new CatchTiming(QuickBatch.Unknown).Write()
            }, _ct);

    private async Task RetryAsync(IServiceProvider services)
    {
        var store = services.GetRequiredService<ITallyStore>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var foreground = new ForegroundSync(services.GetRequiredService<IConnectivityService>(), services.GetRequiredService<SaveRetry>());
        foreground.Start();
        try
        {
            for (var i = 0; i < 100; i++)
            {
                if ((await store.PendingAsync(_ct)).Count == 0 && (await catches.GetDirtyAsync(_ct)).Count == 0) return;
                await Task.Delay(50, _ct);
            }
            (await store.PendingAsync(_ct)).Should().BeEmpty();
            (await catches.GetDirtyAsync(_ct)).Should().BeEmpty();
        }
        finally { foreground.Stop(); }
    }
}
