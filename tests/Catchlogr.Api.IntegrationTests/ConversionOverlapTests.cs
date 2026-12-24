using Catchlogr.Application.Exceptions;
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
    private readonly string? _socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
    private string? _overlap;
    private const string Pike = "urn:lsid:dyntaxa.se:Taxon:206139";

    private async Task PauseAsync(int count, CancellationToken ct)
    {
        if (_overlap is null || _committed.Task.IsCompleted) return;
        if (count == (_overlap == "Detail" ? 1 : 0))
        {
            _first.TrySetResult();
            await _second.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        else
        {
            _second.TrySetResult();
            await _committed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            // EF InMemory inserts the catch before detecting stale tally state and cannot roll back.
            // Simulate that conflict here only. PostgreSQL exercises the real transaction.
            if (_socket is null && _overlap is "Quick" or "Remove")
                throw new ResourceConflictException("Tally changed during save.");
        }
    }

    /// <summary>The first PUT outlives its caller. The newer PUT conflicts and must recover without a manual retry.</summary>
    [Theory]
    [InlineData("Create")]
    [InlineData("Remove")]
    [InlineData("Remove", true)]
    [InlineData("Quick")]
    [InlineData("Detail")]
    public async Task Tally_OverlappingConversionsRetryAutomatically(string overlap, bool priorUndo = false)
    {
        var firstDrafts = overlap == "Detail" ? 1 : 0;
        using var factory = new CatchlogrApiFactory(postgresSocket: _socket);
        await factory.InitializeAsync(_ct);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddScoped<TallyRepository>();
            services.AddScoped<ITallyRepository>(sp => new OverlappingTallyRepository(sp.GetRequiredService<TallyRepository>(), PauseAsync));
        }));
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(host.Server.CreateHandler)));
        var services = session.Services;
        var key = await PrepareAsync(services, overlap, priorUndo);
        var id = await RaceAsync(services, key, overlap);
        var api = services.GetRequiredService<ITallyApi>();
        var catches = services.GetRequiredService<ICatchApiClient>();
        (await catches.GetAllAsync(_ct)).Should().HaveCount(firstDrafts);
        await RetryAsync(services);
        var remote = (await api.ListAsync(_ct)).Single();
        remote.Id.Should().Be(id);
        QuickFish.Remaining(remote.Taps!).Should().BeEmpty();
        var saved = await catches.GetAllAsync(_ct);
        saved.Should().HaveCount(firstDrafts + 1).And.OnlyHaveUniqueItems(c => c.ClientCreateId);
        saved.Should().OnlyContain(c => c.CaughtAt == null && c.Timing!.Precision == QuickBatch.Unknown);
        (await services.GetRequiredService<IFishingTripLocalRepository>().GetAllAsync(_ct)).Single().CatchCount.Should().Be(firstDrafts + 1);
    }

    private async Task<Guid> RaceAsync(IServiceProvider services, TallyKey key, string overlap)
    {
        _overlap = overlap;
        var store = services.GetRequiredService<ITallyStore>();
        var api = services.GetRequiredService<ITallyApi>();
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>().GetByIdAsync(key.TripId, _ct);
        var parent = Guid.Parse(trip!.ServerId!);
        var scope = services.GetRequiredService<ILocalDatabase>().Connection;
        if (overlap == "Remove") await store.SetAsync(scope, key, false, _ct);
        if (overlap == "Quick") await AddQuickAsync(services, key);
        if (overlap == "Detail") await AttachAsync(services, key);
        var row = (await store.PendingAsync(_ct)).Single();
        // Send the original PUT independently so its eventual reply never reaches SQLite.
        var late = api.SaveAsync(row.ToRequest(parent) with { Details = row.Drafts() }, _ct);
        await _first.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        if (overlap == "Remove") await store.SetAsync(scope, key, true, _ct);
        if (overlap is "Create" or "Remove") await AddQuickAsync(services, key);
        await AttachAsync(services, key);
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var conflict = sync.RefreshAsync(_ct);
        await late;
        _committed.SetResult();
        await conflict;
        var pending = (await store.PendingAsync(_ct)).Single();
        pending.Drafts().Should().ContainSingle();
        var snapshot = (await api.ListAsync(_ct)).Single();
        snapshot.Id.Should().Be(row.ClientCreateId!.Value);
        await store.MergeAsync([snapshot, snapshot], _ct);
        (await store.PendingAsync(_ct)).Single().Should().BeEquivalentTo(pending);
        return snapshot.Id;
    }

    private async Task<TallyKey> PrepareAsync(IServiceProvider services, string overlap, bool priorUndo)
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
        if (overlap != "Create") await store.SetAsync(db.Connection, key, true, _ct);
        if (priorUndo)
        {
            await store.TapAsync(db.Connection, key, new(Guid.NewGuid(), DateTime.UtcNow), _ct);
            await store.TapAsync(db.Connection, key, new(Guid.NewGuid(), null), _ct);
        }
        if (overlap == "Detail")
            await store.TapAsync(db.Connection, key, new(_source, null, new(2, QuickBatch.Unknown)), _ct);
        await services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        if (overlap == "Create") await store.SetAsync(db.Connection, key, true, _ct);
        return key;
    }

    private Task AddQuickAsync(IServiceProvider services, TallyKey key) =>
        services.GetRequiredService<ITallyStore>().TapAsync(services.GetRequiredService<ILocalDatabase>().Connection,
            key, new(_source, null, new(1, QuickBatch.Unknown)), _ct);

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
