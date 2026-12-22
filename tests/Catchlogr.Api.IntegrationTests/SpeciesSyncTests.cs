using Catchlogr.Domain.Entities;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Infrastructure.Persistence;
using Catchlogr.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.ViewModels;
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

    /// <summary>A committed PUT survives loss of its reply, local restart and a fresh account download.</summary>
    [Fact]
    public Task Tally_LostReplyThenRecreationAfterMissedSnapshot()
    {
        var now = DateTime.UtcNow;
        return ReplayAsync(Enumerable.Range(0, 10).Select(i => new QuickTap(Guid.NewGuid(), now.AddTicks(-i))).ToArray());
    }

    /// <summary>One tap, six earlier fish and three unknowns survive a lost PUT acknowledgement.</summary>
    [Fact]
    public async Task Tally_MixedReplay()
    {
        var now = DateTime.UtcNow;
        QuickTap[] additions = [
            new(Guid.NewGuid(), now),
            new(Guid.NewGuid(), null) { Batch = new(6, QuickBatch.Approximate, now.AddHours(-2), now.AddHours(-1)) },
            new(Guid.NewGuid(), null) { Batch = new(3, QuickBatch.Unknown) }
        ];
        var history = await ReplayAsync(additions);
        history.Skip(3).Select(t => t.UndoOf).Should().Equal(Enumerable.Repeat<Guid?>(additions[2].Id, 3)
            .Concat(Enumerable.Repeat<Guid?>(additions[1].Id, 6)).Append(additions[0].Id));
    }

    private bool DropTally(HttpRequestMessage request)
    {
        if (_dropped) return _offline;
        if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.StartsWith("/api/tallies/", StringComparison.Ordinal))
            _offline = _dropped = true;
        return _offline;
    }

    /// <summary>Retry a committed conversion after restart, then edit and delete without restoring quick units.</summary>
    [Theory]
    [InlineData("Exact")]
    [InlineData("Unknown")]
    [InlineData("Approximate")]
    public async Task Tally_DetailLostReply(string precision)
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), DropTally))));
        var services = session.Services;
        var user = await LoginAsync(services);
        var db = services.GetRequiredService<ILocalDatabase>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var trip = await trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        var now = DateTime.UtcNow;
        QuickBatch? batch = precision switch
        {
            "Exact" => null,
            "Unknown" => new(10, precision),
            _ => new(10, precision, now.AddMinutes(-10), now)
        };
        var timing = await ConvertAsync(services, new(trip, Pike, null), batch);
        await sync.SyncAsync(_ct);
        _dropped.Should().BeTrue();
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        (await trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(9);
        var attached = (await catches.GetAllAsync(_ct)).Single();
        attached.Note = "edited after lost reply";
        await catches.UpdateAsync(attached, _ct);
        await catches.AddAsync(new() { FishingTripLocalId = trip, Species = "Pike", SpeciesId = Pike, CaughtAt = DateTime.UtcNow }, _ct);
        _offline = false;
        await sync.SyncAsync(_ct);
        (await catches.GetDirtyAsync(_ct)).Should().BeEmpty();
        await CheckDownloadAsync(factory, timing);
        await MoveAndDeleteAsync(services, (await catches.GetByIdAsync(attached.Id, _ct))!);
    }

    /// <summary>A pending exact detail can be corrected or deleted before a narrower trip first uploads.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tally_ChangeBeforeFirstUpload(bool delete)
    {
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true,
            postgresSocket: Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET"));
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        await using var session = CreateSession(factory, new());
        var services = session.Services;
        await LoginAsync(services);
        var trips = services.GetRequiredService<IFishingTripLocalRepository>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var id = await trips.AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        await ConvertAsync(services, new(id, Pike, null), null);
        var fish = (await catches.GetAllAsync(_ct)).Single();
        var trip = (await trips.GetByIdAsync(id, _ct))!;
        trip.EndTime = fish.CaughtAt!.Value.AddMinutes(-1);
        trip.IsActive = false;
        if (delete) await catches.DeleteAsync(fish.Id, _ct);
        else
        {
            fish.CaughtAt = trip.EndTime;
            await catches.UpdateAsync(fish, _ct);
        }
        await trips.UpdateAsync(trip, _ct);
        await services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        (await catches.GetDirtyAsync(_ct)).Should().BeEmpty();
        (await services.GetRequiredService<ITallyStore>().PendingAsync(_ct)).Should().BeEmpty();
        (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(_ct)).Should().HaveCount(delete ? 0 : 1);
        (await trips.GetAllAsync(_ct)).Single().CatchCount.Should().Be(delete ? 8 : 9);
    }

    private async Task<CatchTiming?> ConvertAsync(IServiceProvider services, Sync.Entities.TallyKey key, QuickBatch? batch)
    {
        var db = services.GetRequiredService<ILocalDatabase>();
        var store = services.GetRequiredService<ITallyStore>();
        var trip = key.TripId;
        await store.SetAsync(db.Connection, key, true, _ct);
        var now = DateTime.UtcNow;
        var first = new QuickTap(Guid.NewGuid(), batch is null ? now : null) { Batch = batch };
        QuickTap[] additions = batch is null
            ? [first, .. Enumerable.Range(1, 9).Select(i => new QuickTap(Guid.NewGuid(), now.AddTicks(i)))] : [first];
        await CountAndUndoAsync(store, db, trip, additions);
        var timing = CatchTiming.From(batch);
        var fish = new Sync.Entities.CatchLocalEntity
        {
            ClientCreateId = Guid.NewGuid(), DetailOf = first.Id, FishingTripLocalId = trip, Species = "Pike",
            SpeciesId = Pike, CaughtAt = first.CaughtAt, TimingJson = timing?.Write()
        };
        await store.AttachAsync(db.Connection, key, fish, _ct);
        await store.AttachAsync(db.Connection, key, fish, _ct);
        return timing;
    }

    private async Task CheckDownloadAsync(CatchlogrApiFactory factory, CatchTiming? timing)
    {
        await using var fresh = CreateSession(factory, new());
        await LoginAsync(fresh.Services);
        await fresh.Services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        var catches = await fresh.Services.GetRequiredService<ICatchLocalRepository>().GetAllAsync(_ct);
        catches.Should().HaveCount(2);
        var fish = catches.Single(c => c.Note == "edited after lost reply");
        CatchTiming.Read(fish.TimingJson).Should().Be(timing);
        fish.CaughtAt.HasValue.Should().Be(timing is null);
        await VerifyTotalsAsync(fresh.Services, fish);
    }

    private async Task VerifyTotalsAsync(IServiceProvider services, Sync.Entities.CatchLocalEntity fish)
    {
        var view = services.GetRequiredService<FishingTripDetailsViewModel>();
        view.TripLocalIdQuery = fish.FishingTripLocalId.ToString();
        await view.OnPageAppearingAsync(_ct);
        view.CatchesCount.Should().Be(10);
        view.Tallies!.Rows.Single().Quick.Should().Be(8);
        view.Tallies.Rows.Single().Total.Should().Be(10);
    }

    private async Task MoveAndDeleteAsync(IServiceProvider services, Sync.Entities.CatchLocalEntity fish)
    {
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var store = services.GetRequiredService<ITallyStore>();
        var db = services.GetRequiredService<ILocalDatabase>();
        var trip = fish.FishingTripLocalId;
        fish.SpeciesId = Perch;
        fish.Species = "abborre";
        await catches.UpdateAsync(fish, _ct);
        await store.SetAsync(db.Connection, new(trip, Perch, null), true, _ct);
        var view = services.GetRequiredService<FishingTripDetailsViewModel>();
        view.TripLocalIdQuery = trip.ToString();
        await view.OnPageAppearingAsync(_ct);
        view.Tallies!.Rows.Single(t => t.SpeciesId == Pike).Total.Should().Be(9);
        view.Tallies.Rows.Single(t => t.SpeciesId == Perch).Total.Should().Be(1);
        await catches.DeleteAsync(fish.Id, _ct);
        await services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        await view.LoadAsync(_ct);
        view.CatchesCount.Should().Be(9);
        view.Tallies.Rows.Single(t => t.SpeciesId == Pike).Quick.Should().Be(8);
        (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(_ct)).Should().ContainSingle();
    }

    private async Task<QuickTap[]> ReplayAsync(QuickTap[] additions)
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), DropTally))));
        var services = session.Services;
        var user = await LoginAsync(services);
        var db = services.GetRequiredService<ILocalDatabase>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var store = services.GetRequiredService<ITallyStore>();
        var api = services.GetRequiredService<ITallyApi>();
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>()
            .AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        await store.SetAsync(db.Connection, new(trip, Pike, null), true, _ct);
        var key = (await store.PendingAsync(_ct)).Single().ClientCreateId;
        var taps = await CountAndUndoAsync(store, db, trip, additions);
        await sync.SyncAsync(_ct);
        _dropped.Should().BeTrue();
        (await store.PendingAsync(_ct)).Should().ContainSingle();
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        _offline = false;
        await sync.SyncAsync(_ct);
        (await store.PendingAsync(_ct)).Should().BeEmpty();
        var remote = (await api.ListAsync(_ct)).Single();
        remote.Id.Should().Be(key!.Value);
        remote.Taps.Should().Equal(taps);
        await VerifyFreshDownloadAsync(factory, taps);
        for (var i = 0; i < 9; i++)
            await store.TapAsync(db.Connection, new(trip, Pike, null), new(Guid.NewGuid(), null), _ct);
        await store.SetAsync(db.Connection, new(trip, Pike, null), false, _ct);
        await sync.SyncAsync(_ct);
        (await api.ListAsync(_ct)).Single().Removed.Should().BeTrue();
        await RecreateAfterPartialDownloadAsync(factory);
        var saved = (await api.ListAsync(_ct)).Single();
        saved.Id.Should().Be(key.Value);
        saved.Removed.Should().BeFalse();
        saved.Revision.Should().Be(taps.Length + 12);
        saved.Taps.Should().HaveCount(taps.Length + 9);
        (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(_ct)).Should().BeEmpty();
        return saved.Taps!;
    }

    private async Task<QuickTap[]> CountAndUndoAsync(ITallyStore store, ILocalDatabase db, int trip, QuickTap[] taps)
    {
        var key = new Sync.Entities.TallyKey(trip, Pike, null);
        foreach (var tap in taps)
            await store.TapAsync(db.Connection, key, new(tap.Id, tap.CaughtAt, tap.Batch), _ct);
        var undo = new QuickTap(Guid.NewGuid(), null, taps[^1].Id);
        await store.TapAsync(db.Connection, key, new(undo.Id, null), _ct);
        await store.TapAsync(db.Connection, key, new(undo.Id, null), _ct);
        await store.TapAsync(db.Connection, key, new(taps[^1].Id, taps[^1].CaughtAt, taps[^1].Batch), _ct);
        await Assert.ThrowsAsync<TripValidationException>(() => store.SetAsync(db.Connection, key, false, _ct));
        return [.. taps, undo];
    }

    private async Task VerifyFreshDownloadAsync(CatchlogrApiFactory factory, QuickTap[] taps)
    {
        await using var fresh = CreateSession(factory, new());
        var services = fresh.Services;
        await LoginAsync(services);
        await services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        var trip = (await services.GetRequiredService<IFishingTripLocalRepository>().GetAllAsync(_ct)).Single();
        trip.CatchCount.Should().Be(9);
        var store = services.GetRequiredService<ITallyStore>();
        QuickTap.Read((await store.ListAsync(trip.Id, _ct)).Single().TapHistory).Should().Equal(taps);
    }

    private async Task RecreateAfterPartialDownloadAsync(CatchlogrApiFactory factory)
    {
        await using var fresh = CreateSession(factory, new());
        var services = fresh.Services;
        await LoginAsync(services);
        await services.GetRequiredService<IFishingTripSyncService>().SyncAsync(_ct);
        var trip = (await services.GetRequiredService<IFishingTripLocalRepository>().GetAllAsync(_ct)).Single();
        var store = services.GetRequiredService<ITallyStore>();
        await store.SetAsync(services.GetRequiredService<ILocalDatabase>().Connection, new(trip.Id, Pike, null), true, _ct);
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        await sync.SyncAsync(_ct);
        await sync.RefreshAsync(_ct);
        (await store.PendingAsync(_ct)).Should().BeEmpty();
        (await store.ListAsync(trip.Id, _ct)).Should().ContainSingle();
    }

    /// <summary>Even the losing insert must never materialize another account's private name.</summary>
    [Fact]
    public async Task PrivateReplay_DoesNotLoadForeignRows()
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(postgresSocket: socket);
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        var other = $"second-{Guid.NewGuid():N}@example.com";
        await RegisterConfirmedAsync(factory, client, other);
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<CatchlogrDbContext>();
        var owner = (await db.Users.SingleAsync(u => u.Email == _email, _ct)).Id;
        var stranger = (await db.Users.SingleAsync(u => u.Email == other, _ct)).Id;
        var winner = new CustomSpecies(Guid.NewGuid(), owner, "Private");
        var repository = new CustomSpeciesRepository(db);
        await repository.AddAsync(winner, _ct);
        db.ChangeTracker.Clear();
        var foreign = winner with { UserId = stranger, Name = "Other" };
        (await repository.AddAsync(foreign, _ct)).Should().BeNull();
        db.ChangeTracker.Entries<CustomSpecies>().Should().BeEmpty();

        if (socket is null) return;
        var options = services.GetRequiredService<DbContextOptions<CatchlogrDbContext>>();
        await CheckConcurrentReplayAsync(options, winner, stranger);
        await CheckConcurrentReplayAsync(options, winner, owner);
    }

    private async Task CheckConcurrentReplayAsync(DbContextOptions<CatchlogrDbContext> options,
        CustomSpecies template, Guid claimant)
    {
        var winner = template with { Id = Guid.NewGuid() };
        var settings = new DbContextOptionsBuilder<CatchlogrDbContext>(options)
            .AddInterceptors(new ConcurrentSpeciesInsert(options, winner)).Options;
        await using var losingContext = new CatchlogrDbContext(settings);
        var repository = new CustomSpeciesRepository(losingContext);
        var replay = await repository.AddAsync(winner with { UserId = claimant, Name = "Other" }, _ct);
        replay.Should().Be(winner.UserId == claimant ? winner : null);
        losingContext.ChangeTracker.Entries<CustomSpecies>().Should().NotContain(e => e.Entity.UserId != claimant);
    }

    /// <summary>A lost private create leaves both dependent writes pending until replay.</summary>
    [Fact]
    public async Task PrivateChoice_RestartReplayAndFreshAccountDownload_ReusesOneIdentity()
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        bool LosePrivate(HttpRequestMessage request)
        {
            if (_dropped) return _offline;
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/custom-species")
                _dropped = _offline = true;
            return _offline;
        }
        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), LosePrivate))));
        var services = session.Services;
        var user = await LoginAsync(services);
        var db = services.GetRequiredService<ILocalDatabase>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>()
            .AddAsync(new() { Name = "Lake", StartTime = DateTime.UtcNow.AddDays(-1) }, _ct);
        await db.Connection.ExecuteAsync("DROP TABLE CustomSpeciesLocalEntity");
        await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN CustomSpeciesId");
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        var id = await LogPrivateAsync(services, trip, true);
        var memberships = services.GetRequiredService<ITallyStore>();
        await memberships.SetAsync(db.Connection, new(trip, null, id), true, _ct);
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        (await LogPrivateAsync(services, trip, false)).Should().Be(id);
        await sync.SyncAsync(_ct);
        _dropped.Should().BeTrue();
        (await catches.GetDirtyAsync(_ct)).Should().HaveCount(2);
        (await memberships.PendingAsync(_ct)).Should().ContainSingle();
        _offline = false;
        var api = services.GetRequiredService<ICatchApiClient>();
        (await api.GetAllAsync(_ct)).Should().BeEmpty();
        await sync.SyncAsync(_ct);
        (await catches.GetDirtyAsync(_ct)).Should().BeEmpty();
        (await api.GetAllAsync(_ct)).Should().HaveCount(2).And.OnlyContain(c => c.CustomSpeciesId == id && c.SpeciesId == null);
        await using var fresh = CreateSession(factory, new());
        await LoginAsync(fresh.Services);
        await fresh.Services.GetRequiredService<ISyncOrchestrator>().SyncAsync(_ct);
        var choices = fresh.Services.GetRequiredService<ICustomSpeciesStore>();
        (await choices.ListAsync(_ct)).Should().ContainSingle().Which.Id.Should().Be(id);
        var downloaded = await fresh.Services.GetRequiredService<ICatchLocalRepository>().GetAllAsync(_ct);
        downloaded.Should().HaveCount(2).And.OnlyContain(c => c.CustomSpeciesId == id && c.Species == "gös");
        var details = fresh.Services.GetRequiredService<FishingTripDetailsViewModel>();
        details.TripLocalIdQuery = downloaded.First().FishingTripLocalId.ToString();
        await details.OnPageAppearingAsync(_ct);
        var tally = details.Tallies!.Rows.Should().ContainSingle().Which;
        tally.CustomSpeciesId.Should().Be(id);
        tally.Total.Should().Be(2);
        await CorrectChoiceAsync(services, id);
    }

    private async Task CorrectChoiceAsync(IServiceProvider services, Guid id)
    {
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var api = services.GetRequiredService<ICatchApiClient>();
        var fish = (await catches.GetAllAsync(_ct)).First();
        fish.CustomSpeciesId = null;
        fish.SpeciesId = Pike;
        fish.Species = "gädda";
        await catches.UpdateAsync(fish, _ct);
        await sync.SyncAsync(_ct);
        var canonical = (await api.GetAllAsync(_ct)).Single(c => c.SpeciesId == Pike);
        canonical.CustomSpeciesId.Should().BeNull();
        fish = (await catches.GetByIdAsync(fish.Id, _ct))!;
        fish.SpeciesId = null;
        fish.Species = "gös";
        fish.CustomSpeciesId = id;
        await catches.UpdateAsync(fish, _ct);
        await sync.SyncAsync(_ct);
        var restored = (await api.GetByIdAsync(canonical.Id, _ct))!;
        restored.SpeciesId.Should().BeNull();
        restored.CustomSpeciesId.Should().Be(id);
        restored.OriginalSpecies.Should().BeNull();
    }

    private async Task<Guid> LogPrivateAsync(IServiceProvider services, int trip, bool create)
    {
        var form = services.GetRequiredService<AddEditCatchViewModel>();
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["tripLocalId"] = trip });
        await form.Picker.RefreshCommand.ExecutionTask!;
        form.Picker.Query = "gös";
        form.Picker.Results.Should().Contain(c => c.Fish != null);
        if (create)
            await form.Picker.CreatePrivateCommand.ExecuteAsync(null);
        else
            await form.Picker.SelectCommand.ExecuteAsync(form.Picker.Results.Single(c => c.Private != null));
        form.Picker.Selection.Should().Contain("Private");
        await form.SaveCommand.ExecuteAsync(null);
        return form.Picker.CustomSpeciesId!.Value;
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

    /// <summary>A pending legacy create or edit can be identified without losing long offline text.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentifyAfterUpgrade_SyncsFullOfflineText(bool previouslyUploaded)
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true, postgresSocket: socket);
        await factory.InitializeAsync(_ct);
        using var client = factory.CreateClient();
        await RegisterConfirmedAsync(factory, client, _email);
        await using var session = CreateSession(factory, new());
        var services = session.Services;
        var user = await LoginAsync(services);
        var db = services.GetRequiredService<ILocalDatabase>();
        var sync = services.GetRequiredService<ISyncOrchestrator>();
        var catches = services.GetRequiredService<ICatchLocalRepository>();
        var instant = DateTime.UtcNow.Date.AddDays(-1).AddTicks(1234567);
        var trip = await services.GetRequiredService<IFishingTripLocalRepository>()
            .AddAsync(new() { Name = "Lake", StartTime = instant.AddHours(-1) }, _ct);
        var id = await catches.AddAsync(new()
            { FishingTripLocalId = trip, Species = "earlier text", CaughtAt = instant }, _ct);
        if (previouslyUploaded)
            await sync.SyncAsync(_ct);
        var pending = (await catches.GetByIdAsync(id, _ct))!;
        (pending.ServerId is not null).Should().Be(previouslyUploaded);
        var original = "  löja " + new string('ö', 92) + "  ";
        pending.Species = original;
        await catches.UpdateAsync(pending, _ct);
        await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN SpeciesId");
        await db.Connection.ExecuteAsync("ALTER TABLE CatchLocalEntity DROP COLUMN OriginalSpecies");
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        await IdentifyAsync(services, id, original);
        await db.CloseAsync(_ct);
        await db.ActivateAsync(user, _ct);
        await sync.SyncAsync(_ct);
        await sync.SyncAsync(_ct);

        (await catches.GetDirtyAsync(_ct)).Should().BeEmpty();
        var saved = (await catches.GetByIdAsync(id, _ct))!;
        saved.OriginalSpecies.Should().Be(original);
        saved.CaughtAt.Should().Be(instant);
        saved.SpeciesId.Should().Be("urn:lsid:dyntaxa.se:Taxon:6000083");
        var remote = (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(_ct)).Single();
        remote.Id.ToString().Should().Be(saved.ServerId);
        remote.Species.Should().Be("siklöja");
        remote.SpeciesId.Should().Be(saved.SpeciesId);
        remote.OriginalSpecies.Should().Be(original);
    }

    private async Task IdentifyAsync(IServiceProvider services, int id, string original)
    {
        var form = services.GetRequiredService<AddEditCatchViewModel>();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        form.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(form.IsEditMode))
                loaded.TrySetResult();
        };
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["catchLocalId"] = id });
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await form.Picker.RefreshCommand.ExecutionTask!;
        form.Species.Should().Be(original);
        form.Picker.Query = "löja";
        await form.Picker.SelectCommand.ExecuteAsync(form.Picker.Results.Single(f => f.Fish != null && f.Fish.Scientific == "Coregonus albula"));
        await form.SaveCommand.ExecuteAsync(null);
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
