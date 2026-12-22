using System.Net;
using System.Net.Http.Json;
using Catchlogr.Contracts.AuthenticationDTOs;
using Catchlogr.Mobile.DevHost;
using Microsoft.Extensions.DependencyInjection;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Shared authenticated API and HTTP transport setup for DevHost scenarios.</summary>
internal static class DevHostTestSetup
{
    internal const string Password = "reeds beside quiet water";

    internal static DevHostSession CreateSession(CatchlogrApiFactory factory, DevHostOptions options, bool rejectUpload = false)
        => DevHostSession.Create(options, services => services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => rejectUpload
                ? new RejectTripUploadHandler(factory.Server.CreateHandler())
                : factory.Server.CreateHandler())));

    internal static async Task RegisterConfirmedAsync(CatchlogrApiFactory factory, HttpClient client, string email)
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
