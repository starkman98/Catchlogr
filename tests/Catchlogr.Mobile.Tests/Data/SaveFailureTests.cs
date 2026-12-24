using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using NSubstitute;
using Catchlogr.Mobile.Tests.Authentication;
using FluentAssertions;
using System.Net;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Failed saves must preserve enough information for recovery.</summary>
public sealed class SaveFailureTests
{
    /// <summary>Distinguish rejected input, expired credentials and unavailable service.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Create_ReportsStatus(HttpStatusCode status)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(status)))) { BaseAddress = new("https://example.test") };
        var client = new FishingTripApiClient(http);
        var save = () => client.CreateAsync(new("Lake", null, null, null, null, null,
            DateTime.UtcNow, null, null), TestContext.Current.CancellationToken);

        (await save.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(status);
    }

    /// <summary>Expired sessions cannot send pending writes without a bearer token.</summary>
    [Fact]
    public async Task RejectedRefresh_StopsBeforeSendingPendingData()
    {
        var root = Directory.CreateTempSubdirectory();
        var session = new AccountSession();
        var db = new LocalDatabase(new() { RootDirectory = root.FullName }, session);
        var user = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await db.ActivateAsync(user, ct);
            var tokens = Substitute.For<ITokenStore>();
            tokens.GetCurrentUserIdAsync().Returns(user);
            tokens.GetRefreshTokenAsync().Returns("expired");
            using var refresh = new HttpClient(new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)))) { BaseAddress = new("https://example.test") };
            var auth = new AuthenticationService(refresh, tokens, TimeProvider.System, session);
            using var client = new HttpClient(new AuthenticationMessageHandler(auth)
            {
                InnerHandler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Unexpected upload"))
            }) { BaseAddress = refresh.BaseAddress };
            var save = () => session.RunAsync(token => client.PostAsync("api/fishing-trips", null, token), ct);
            (await save.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            tokens.Received().Clear();
        }
        finally
        {
            await db.CloseAsync(ct);
            root.Delete(true);
        }
    }
}
