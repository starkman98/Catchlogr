using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Mobile.DevHost;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static Catchlogr.Api.IntegrationTests.DevHostTestSetup;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Checks the dashboard form, SQLite restart and authenticated read-back together.</summary>
public sealed class DashboardSyncTests
{
    /// <summary>Both creates can lose their successful replies without duplicating either row.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("catalogue")]
    [InlineData("private")]
    public async Task FirstCatch_ReopensAndReconcilesOneLinkedPair(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(requireConfirmedEmail: true);
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        const string email = "dashboard@example.com";
        await RegisterConfirmedAsync(factory, client, email);
        var replies = new Queue<string>(["/fishing-trips", "/catches"]);
        bool DropReply(HttpRequestMessage request)
        {
            if (request.Method != HttpMethod.Post || !replies.TryPeek(out var suffix))
                return false;
            if (!request.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            replies.Dequeue();
            return true;
        }

        await using var session = DevHostSession.Create(new(), services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => new LostCreateReplyHandler(factory.Server.CreateHandler(), DropReply))));
        var services = session.Services;
        var user = await services.GetRequiredService<IAuthenticationService>().LoginAsync(email, Password, ct);
        var database = services.GetRequiredService<ILocalDatabase>();
        await database.ActivateAsync(user.Id, ct);
        var form = services.GetRequiredService<AddEditCatchViewModel>();
        form.ApplyQueryAttributes(new Dictionary<string, object> { ["firstCatch"] = "1" });
        await form.Picker.RefreshCommand.ExecutionTask!;
        if (kind == "private")
        {
            form.Picker.Query = "gös";
            await form.Picker.CreatePrivateCommand.ExecuteAsync(null);
            form.Picker.CustomSpeciesId.Should().NotBeNull();
        }
        else if (kind == "catalogue")
        {
            form.Picker.Query = "Perca lucioperca";
            await form.Picker.SelectCommand.ExecuteAsync(form.Picker.Results.Single());
        }
        else
            form.Species = "Perch";
        var privateId = form.Picker.CustomSpeciesId;
        await form.SaveCommand.ExecuteAsync(null);

        var sync = services.GetRequiredService<ISyncOrchestrator>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await database.CloseAsync(ct);
            await database.ActivateAsync(user.Id, ct);
            await sync.SyncAsync(ct);
        }
        replies.Should().BeEmpty();
        var trip = (await services.GetRequiredService<IFishingTripApiClient>().GetAllAsync(ct)).Single();
        var fish = (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct)).Single();
        trip.IsActive.Should().BeTrue();
        fish.FishingTripId.Should().Be(trip.Id);
        fish.Species.Should().Be(kind == "text" ? "Perch" : "gös");
        fish.SpeciesId.Should().Be(kind == "catalogue" ? "urn:lsid:dyntaxa.se:Taxon:206199" : null);
        fish.CustomSpeciesId.Should().Be(privateId);
        fish.CaughtAt.Should().Be(trip.StartTime);
        var local = (await services.GetRequiredService<IFishingTripLocalRepository>().GetAllAsync(ct)).Single();
        var detail = (await services.GetRequiredService<ICatchLocalRepository>().GetAllAsync(ct)).Single();
        local.ServerId.Should().Be(trip.Id.ToString());
        detail.CustomSpeciesId.Should().Be(privateId);
        detail.SpeciesId.Should().Be(fish.SpeciesId);
        detail.ServerId.Should().Be(fish.Id.ToString());
        detail.FishingTripLocalId.Should().Be(local.Id);
        await VerifyHistoryAsync(services, kind, ct);
        local.IsDirty.Should().BeFalse();
        detail.IsDirty.Should().BeFalse();
    }

    private static async Task VerifyHistoryAsync(IServiceProvider services, string kind, CancellationToken ct)
    {
        var dashboard = services.GetRequiredService<FishingTripsViewModel>();
        await dashboard.ResumeActiveAsync(ct);
        var history = dashboard.History;
        history.Results.Single().CatchCount.Should().Be(1);
        history.Picker.Query = kind == "text" ? "Perch" : "gös";
        var choice = kind == "private"
            ? history.Picker.Results.Single(x => x.Private != null)
            : history.Picker.Results.First(x => x.Fish != null);
        await history.Picker.SelectCommand.ExecuteAsync(choice);
        history.Results.Should().HaveCount(kind == "text" ? 0 : 1);
    }
}
