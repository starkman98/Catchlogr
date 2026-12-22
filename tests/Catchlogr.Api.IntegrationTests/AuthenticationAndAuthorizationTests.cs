using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Catchlogr.Contracts.AuthenticationDTOs;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Contracts.PhotoDTOs;
using FluentAssertions;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>
/// Exercises bearer authentication and cross-account resource isolation over HTTP.
/// </summary>
public sealed class AuthenticationAndAuthorizationTests
{
    private const string Password = "reeds beside quiet water";

    /// <summary>Reject unauthorized, malformed and exhausted conversions before committing either side.</summary>
    [Fact]
    public async Task Tally_DetailRequiresOneAvailableOwnedUnit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(postgresSocket: Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET"));
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        var (owner, other, trip) = await CreateOwnedTripScenarioAsync(client, $"detail-{Guid.NewGuid():N}");
        var source = new QuickTap(Guid.NewGuid(), null) { Batch = new(1, QuickBatch.Unknown) };
        var marker = new QuickTap(Guid.NewGuid(), null) { DetailOf = source.Id };
        const string species = "urn:lsid:dyntaxa.se:Taxon:206139";
        var fish = new CreateCatchRequest("Pike", null, null, null, null, null, null, null, null, null,
            marker.Id, species, Timing: new(QuickBatch.Unknown));
        var request = new TallyDto(Guid.NewGuid(), trip.Id, species, null, 2, false, [source, marker], [new(fish)]);
        var path = $"/api/tallies/{request.Id}";
        Task<HttpResponseMessage> Put(TallyDto body) =>
            SendAuthorizedJsonAsync(client, HttpMethod.Put, path, owner.AccessToken, body);
        (await client.PutAsJsonAsync(path, request, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAuthorizedJsonAsync(client, HttpMethod.Put, path, other.AccessToken, request))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Put(request with { Details = null })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var invalid = fish with { Timing = new(QuickBatch.Approximate, DateTime.UtcNow) };
        (await Put(request with { Details = [new(invalid)] })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Put(request with { Details = [new(fish with { CaughtAt = DateTime.UtcNow })] }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Put(request)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Put(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        var next = marker with { Id = Guid.NewGuid() };
        (await Put(request with { Revision = 3, Taps = [source, marker, next],
            Details = [new(fish with { ClientCreateId = next.Id })] })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var response = await SendAuthorizedAsync(client, HttpMethod.Get, "/api/catches", owner.AccessToken);
        var saved = (await response.Content.ReadFromJsonAsync<CatchResponse[]>(ct)).Should().ContainSingle().Which;
        saved.ClientCreateId.Should().Be(marker.Id);
        saved.CaughtAt.Should().BeNull();
        saved.Timing.Should().Be(fish.Timing);
    }

    /// <summary>Tally replay cannot resurrect a removal or cross an ownership boundary.</summary>
    [Fact]
    public async Task Tally_RequiresOwnedTripAndSpeciesAndPreservesNewestRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new CatchlogrApiFactory(postgresSocket: Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET"));
        await factory.InitializeAsync(ct);
        using var client = factory.CreateClient();
        var (owner, other, trip) = await CreateOwnedTripScenarioAsync(client, $"tally-{Guid.NewGuid():N}");
        var second = await CreateTripAsync(client, other.AccessToken, "Other");
        var custom = new CustomSpeciesDto(Guid.NewGuid(), "gös");
        (await SendAuthorizedJsonAsync(client, HttpMethod.Post, "/api/custom-species", owner.AccessToken, custom)).EnsureSuccessStatusCode();
        const string path = "/api/tallies";
        var id = Guid.NewGuid();
        var create = new { id, tripId = trip.Id, customSpeciesId = custom.Id, revision = 1, removed = false };
        Task<HttpResponseMessage> Put(string token, object body) =>
            SendAuthorizedJsonAsync(client, HttpMethod.Put, $"{path}/{id}", token, body);
        (await client.GetAsync(path, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.PutAsJsonAsync($"{path}/{id}", create, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Put(other.AccessToken, create)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Put(other.AccessToken, create with { tripId = second.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Put(owner.AccessToken, new { id, tripId = trip.Id, speciesId = "gös", revision = 1 }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var created = await Put(owner.AccessToken, create);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        created.Headers.Location!.OriginalString.Should().Be($"{path}/{id}");
        using var replay = await Put(owner.AccessToken, create);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replay.Content.ReadAsStringAsync(ct)).Should().Be(await created.Content.ReadAsStringAsync(ct));
        (await Put(owner.AccessToken, create with { revision = 2, removed = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Put(owner.AccessToken, create)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var list = await SendAuthorizedAsync(client, HttpMethod.Get, path, owner.AccessToken);
        var rows = await list.Content.ReadFromJsonAsync<System.Text.Json.JsonElement[]>(ct);
        rows.Should().ContainSingle().Which.GetProperty("removed").GetBoolean().Should().BeTrue();
        var tap = new { id = Guid.NewGuid(), caughtAt = DateTime.UtcNow };
        var counted = new { id, tripId = trip.Id, customSpeciesId = custom.Id, revision = 4, removed = false, taps = new[] { tap } };
        (await Put(other.AccessToken, counted)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Put(owner.AccessToken, counted)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Put(owner.AccessToken, counted)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Put(owner.AccessToken, counted with { revision = 5, removed = true })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Put(owner.AccessToken, create with { revision = 5, removed = true })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Put(owner.AccessToken, counted with { revision = 5, taps = [tap, tap] })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var group = new QuickTap(Guid.NewGuid(), null) { Batch = new(3, QuickBatch.Unknown) };
        var grouped = new TallyDto(id, trip.Id, null, custom.Id, 5, false, [new(tap.id, tap.caughtAt), group]);
        (await Put(other.AccessToken, grouped)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Put(owner.AccessToken, grouped)).StatusCode.Should().Be(HttpStatusCode.OK);
        var rewrite = grouped with { Revision = 6, Taps = [grouped.Taps![0], group with { Batch = new(2, QuickBatch.Unknown) }] };
        (await Put(owner.AccessToken, rewrite)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var invalid = new QuickTap(Guid.NewGuid(), null) { Batch = new(1, QuickBatch.Approximate, tap.caughtAt) };
        (await Put(owner.AccessToken, grouped with { Revision = 6, Taps = [.. grouped.Taps!, invalid] }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var denied = await SendAuthorizedAsync(client, HttpMethod.Get, path, other.AccessToken);
        (await denied.Content.ReadAsStringAsync(ct)).Should().Be("[]");
    }

    /// <summary>Verifies that a new account can register.</summary>
    [Fact]
    public async Task Register_NewAccount_Succeeds()
    {
        using var scenario = await ApiScenario.CreateAsync();

        using var response = await RegisterAsync(
            scenario.Client,
            "new@example.com");

        response.IsSuccessStatusCode.Should().BeTrue();
    }

    /// <summary>Verifies that duplicate email registration fails.</summary>
    [Fact]
    public async Task Register_DuplicateEmail_Fails()
    {
        using var scenario = await ApiScenario.CreateAsync();
        using var first = await RegisterAsync(scenario.Client, "same@example.com");

        using var duplicate = await RegisterAsync(
            scenario.Client,
            "same@example.com");

        first.IsSuccessStatusCode.Should().BeTrue();
        duplicate.IsSuccessStatusCode.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that confirmation is required and the emailed link enables login.
    /// </summary>
    [Fact]
    public async Task EmailConfirmation_RegistrationLink_EnablesLogin()
    {
        using var scenario = await ApiScenario.CreateAsync(
            requireConfirmedEmail: true);
        using var registration = await RegisterAsync(
            scenario.Client,
            "confirm@example.com");

        using var beforeConfirmation = await scenario.Client.PostAsJsonAsync(
            "/api/auth/login?useCookies=false",
            new LoginRequest("confirm@example.com", Password),
            TestContext.Current.CancellationToken);
        var confirmationLink = scenario.Factory.EmailSender
            .ConfirmationLinks.Should().ContainSingle().Subject;
        using var confirmation = await scenario.Client.GetAsync(
            new Uri(WebUtility.HtmlDecode(confirmationLink)).PathAndQuery,
            TestContext.Current.CancellationToken);
        var tokens = await LoginAsync(scenario.Client, "confirm@example.com");

        registration.IsSuccessStatusCode.Should().BeTrue();
        beforeConfirmation.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        confirmation.IsSuccessStatusCode.Should().BeTrue();
        tokens.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    /// <summary>Verifies that confirmation email can be requested again.</summary>
    [Fact]
    public async Task ResendConfirmationEmail_UnconfirmedAccount_SendsAnotherLink()
    {
        using var scenario = await ApiScenario.CreateAsync(
            requireConfirmedEmail: true);
        using var registration = await RegisterAsync(
            scenario.Client,
            "resend@example.com");

        using var response = await scenario.Client.PostAsJsonAsync(
            "/api/auth/resendConfirmationEmail",
            new ResendConfirmationEmailRequest("resend@example.com"),
            TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.Should().BeTrue();
        scenario.Factory.EmailSender.ConfirmationLinks.Should().HaveCount(2);
    }

    /// <summary>
    /// Verifies that an emailed reset code changes the account password.
    /// </summary>
    [Fact]
    public async Task PasswordReset_EmailedCode_ChangesPassword()
    {
        const string newPassword = "another quiet water passphrase";
        using var scenario = await ApiScenario.CreateAsync(
            requireConfirmedEmail: true);
        using var registration = await RegisterAsync(
            scenario.Client,
            "reset@example.com");
        var confirmationLink = scenario.Factory.EmailSender
            .ConfirmationLinks.Should().ContainSingle().Subject;
        using var confirmation = await scenario.Client.GetAsync(
            new Uri(WebUtility.HtmlDecode(confirmationLink)).PathAndQuery,
            TestContext.Current.CancellationToken);
        confirmation.EnsureSuccessStatusCode();
        var originalTokens = await LoginAsync(scenario.Client, "reset@example.com");

        using var forgotPassword = await scenario.Client.PostAsJsonAsync(
            "/api/auth/forgotPassword",
            new ForgotPasswordRequest("reset@example.com"),
            TestContext.Current.CancellationToken);
        var resetCode = scenario.Factory.EmailSender.PasswordResetCodes
            .Should().ContainSingle().Subject;
        using var resetPassword = await scenario.Client.PostAsJsonAsync(
            "/api/auth/resetPassword",
            new ResetPasswordRequest(
                "reset@example.com",
                WebUtility.HtmlDecode(resetCode),
                newPassword),
            TestContext.Current.CancellationToken);
        var tokens = await LoginAsync(
            scenario.Client,
            "reset@example.com",
            newPassword);

        forgotPassword.IsSuccessStatusCode.Should().BeTrue();
        resetPassword.IsSuccessStatusCode.Should().BeTrue();
        tokens.AccessToken.Should().NotBeNullOrWhiteSpace();
        using var oldLogin = await scenario.Client.PostAsJsonAsync(
            "/api/auth/login?useCookies=false",
            new LoginRequest("reset@example.com", Password),
            TestContext.Current.CancellationToken);
        oldLogin.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var refresh = await scenario.Client.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshTokenRequest(originalTokens.RefreshToken),
            TestContext.Current.CancellationToken);
        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Verifies that correct credentials return access and refresh tokens.</summary>
    [Fact]
    public async Task Login_CorrectCredentials_ReturnsTokenPair()
    {
        using var scenario = await ApiScenario.CreateAsync();
        using var registration = await RegisterAsync(
            scenario.Client,
            "login@example.com");

        var tokens = await LoginAsync(scenario.Client, "login@example.com");

        tokens.AccessToken.Should().NotBeNullOrWhiteSpace();
        tokens.RefreshToken.Should().NotBeNullOrWhiteSpace();
        tokens.ExpiresIn.Should().BePositive();
    }

    /// <summary>Verifies that incorrect credentials return 401.</summary>
    [Fact]
    public async Task Login_IncorrectCredentials_ReturnsUnauthorized()
    {
        using var scenario = await ApiScenario.CreateAsync();
        using var registration = await RegisterAsync(
            scenario.Client,
            "wrong@example.com");

        using var response = await scenario.Client.PostAsJsonAsync(
            "/api/auth/login?useCookies=false",
            new LoginRequest("wrong@example.com", "WrongPassword1!"),
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Verifies that a protected endpoint rejects a missing token.</summary>
    [Fact]
    public async Task ProtectedEndpoint_MissingToken_ReturnsUnauthorized()
    {
        using var scenario = await ApiScenario.CreateAsync();

        using var response = await scenario.Client.GetAsync(
            "/api/fishing-trips",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Verifies that a valid token can access a protected endpoint.</summary>
    [Fact]
    public async Task ProtectedEndpoint_ValidToken_Succeeds()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var tokens = await RegisterAndLoginAsync(
            scenario.Client,
            "valid@example.com");

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            "/api/fishing-trips",
            tokens.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Verifies that a refresh token produces a new usable token pair.</summary>
    [Fact]
    public async Task Refresh_ValidRefreshToken_ReturnsNewTokenPair()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var original = await RegisterAndLoginAsync(
            scenario.Client,
            "refresh@example.com");

        using var response = await scenario.Client.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshTokenRequest(original.RefreshToken),
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var refreshed = await response.Content.ReadFromJsonAsync<AccessTokenResponse>(
            TestContext.Current.CancellationToken);

        refreshed.Should().NotBeNull();
        refreshed!.AccessToken.Should().NotBeNullOrWhiteSpace();
        refreshed.RefreshToken.Should().NotBeNullOrWhiteSpace();
    }

    /// <summary>Verifies that the current-account endpoint returns the authenticated account.</summary>
    [Fact]
    public async Task Me_ValidToken_ReturnsAuthenticatedAccount()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var tokens = await RegisterAndLoginAsync(
            scenario.Client,
            "me@example.com");

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            "/api/auth/me",
            tokens.AccessToken);
        var account = await response.Content.ReadFromJsonAsync<CurrentUserResponse>(
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        account!.Email.Should().Be("me@example.com");
    }

    /// <summary>Verifies that an invalid bearer token returns 401.</summary>
    [Fact]
    public async Task ProtectedEndpoint_InvalidToken_ReturnsUnauthorized()
    {
        using var scenario = await ApiScenario.CreateAsync();

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            "/api/fishing-trips",
            "invalid-token");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Verifies that an expired bearer token returns 401.</summary>
    [Fact]
    public async Task ProtectedEndpoint_ExpiredToken_ReturnsUnauthorized()
    {
        using var scenario = await ApiScenario.CreateAsync(
            TimeSpan.FromMilliseconds(100));
        var tokens = await RegisterAndLoginAsync(
            scenario.Client,
            "expired@example.com");
        await Task.Delay(
            TimeSpan.FromMilliseconds(250),
            TestContext.Current.CancellationToken);

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            "/api/fishing-trips",
            tokens.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Verifies that each account lists only its own trips.</summary>
    [Fact]
    public async Task Trips_TwoUsers_ReturnOnlyCurrentUsersTrips()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var userA = await RegisterAndLoginAsync(scenario.Client, "a-list@example.com");
        var userB = await RegisterAndLoginAsync(scenario.Client, "b-list@example.com");
        var tripA = await CreateTripAsync(scenario.Client, userA.AccessToken, "A trip");
        var tripB = await CreateTripAsync(scenario.Client, userB.AccessToken, "B trip");

        var tripsA = await GetTripsAsync(scenario.Client, userA.AccessToken);
        var tripsB = await GetTripsAsync(scenario.Client, userB.AccessToken);

        tripsA.Select(trip => trip.Id).Should().Equal(tripA.Id);
        tripsB.Select(trip => trip.Id).Should().Equal(tripB.Id);
    }

    /// <summary>Verifies that another user's trip cannot be retrieved by ID.</summary>
    [Fact]
    public async Task GetTrip_OtherUsersTrip_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var ownership = await CreateOwnedTripScenarioAsync(scenario.Client, "get");

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            $"/api/fishing-trips/{ownership.Trip.Id:D}",
            ownership.UserB.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies that another user's trip cannot be updated.</summary>
    [Fact]
    public async Task UpdateTrip_OtherUsersTrip_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var ownership = await CreateOwnedTripScenarioAsync(scenario.Client, "update");
        var request = CreateUpdateTripRequest("Unauthorized update") with { PlannedEndTime = DateTime.UtcNow.AddDays(1) };

        using var response = await SendAuthorizedJsonAsync(
            scenario.Client,
            HttpMethod.Put,
            $"/api/fishing-trips/{ownership.Trip.Id:D}",
            ownership.UserB.AccessToken,
            request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies that another user's trip cannot be deleted.</summary>
    [Fact]
    public async Task DeleteTrip_OtherUsersTrip_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var ownership = await CreateOwnedTripScenarioAsync(scenario.Client, "delete");

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Delete,
            $"/api/fishing-trips/{ownership.Trip.Id:D}",
            ownership.UserB.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies that another user cannot add a catch to an owned trip.</summary>
    [Fact]
    public async Task CreateCatch_OtherUsersTrip_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var ownership = await CreateOwnedTripScenarioAsync(scenario.Client, "catch");
        var request = CreateCatchRequest();

        using var response = await SendAuthorizedJsonAsync(
            scenario.Client,
            HttpMethod.Post,
            $"/api/fishing-trips/{ownership.Trip.Id:D}/catches",
            ownership.UserB.AccessToken,
            request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies that incremental synchronization is scoped to the current user.</summary>
    [Fact]
    public async Task IncrementalSync_TwoUsers_ReturnsOnlyCurrentUsersChanges()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var userA = await RegisterAndLoginAsync(scenario.Client, "a-sync@example.com");
        var userB = await RegisterAndLoginAsync(scenario.Client, "b-sync@example.com");
        var tripA = await CreateTripAsync(scenario.Client, userA.AccessToken, "A sync trip");
        await CreateTripAsync(scenario.Client, userB.AccessToken, "B sync trip");
        var since = Uri.EscapeDataString(
            new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToString("O"));

        using var response = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            $"/api/fishing-trips?modifiedSince={since}",
            userA.AccessToken);
        var trips = await response.Content.ReadFromJsonAsync<List<FishingTripResponse>>(
            TestContext.Current.CancellationToken);

        trips!.Select(trip => trip.Id).Should().Equal(tripA.Id);
    }

    /// <summary>Verifies private photo ownership for upload, download and deletion.</summary>
    [Fact]
    public async Task PrivatePhoto_CrossUserAccess_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var ownership = await CreateOwnedTripScenarioAsync(scenario.Client, "photo");
        var currentCatch = await CreateCatchAsync(
            scenario.Client,
            ownership.UserA.AccessToken,
            ownership.Trip.Id);
        var photo = await UploadPhotoAsync(
            scenario.Client,
            ownership.UserA.AccessToken,
            currentCatch.Id);

        using var ownerDownload = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            $"/api/photos/{photo.Id:D}",
            ownership.UserA.AccessToken);
        using var otherDownload = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            $"/api/photos/{photo.Id:D}",
            ownership.UserB.AccessToken);
        using var otherDelete = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Delete,
            $"/api/photos/{photo.Id:D}",
            ownership.UserB.AccessToken);

        ownerDownload.StatusCode.Should().Be(HttpStatusCode.OK);
        otherDownload.StatusCode.Should().Be(HttpStatusCode.NotFound);
        otherDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var ownerDelete = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Delete,
            $"/api/photos/{photo.Id:D}",
            ownership.UserA.AccessToken);
        using var deletedDownload = await SendAuthorizedAsync(
            scenario.Client,
            HttpMethod.Get,
            $"/api/photos/{photo.Id:D}",
            ownership.UserA.AccessToken);
        ownerDelete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        deletedDownload.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies that photo upload requires authentication.</summary>
    [Fact]
    public async Task PrivatePhoto_UnauthenticatedUpload_ReturnsUnauthorized()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var user = await RegisterAndLoginAsync(
            scenario.Client,
            "photo-auth@example.com");
        var trip = await CreateTripAsync(
            scenario.Client,
            user.AccessToken,
            "Photo auth trip");
        var currentCatch = await CreateCatchAsync(
            scenario.Client,
            user.AccessToken,
            trip.Id);

        using var response = await SendPhotoUploadAsync(
            scenario.Client,
            null,
            currentCatch.Id);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Verifies that a photo cannot be uploaded to another user's catch.</summary>
    [Fact]
    public async Task PrivatePhoto_OtherUsersCatchUpload_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var ownership = await CreateOwnedTripScenarioAsync(
            scenario.Client,
            "photo-upload");
        var currentCatch = await CreateCatchAsync(
            scenario.Client,
            ownership.UserA.AccessToken,
            ownership.Trip.Id);

        using var response = await SendPhotoUploadAsync(
            scenario.Client,
            ownership.UserB.AccessToken,
            currentCatch.Id);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies that public static upload paths are no longer served.</summary>
    [Fact]
    public async Task LegacyPublicUploadPath_Always_ReturnsNotFound()
    {
        using var scenario = await ApiScenario.CreateAsync();

        using var response = await scenario.Client.GetAsync(
            "/uploads/legacy-photo.jpg",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Active trips are account-scoped and legacy edits cannot reopen an unknown end.</summary>
    [Fact]
    public async Task TripLifecycle_RejectsOverlapAndPreservesUnknownEnd()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var client = scenario.Client;
        var (owner, other, trip) = await CreateOwnedTripScenarioAsync(client, "lifecycle");
        trip.IsActive.Should().BeTrue();
        var path = $"/api/fishing-trips/{trip.Id}";
        Task<HttpResponseMessage> Put(object change) =>
            SendAuthorizedJsonAsync(client, HttpMethod.Put, path, owner.AccessToken, change);
        var edit = CreateUpdateTripRequest("Updated");
        using var duplicate = await SendAuthorizedJsonAsync(client, HttpMethod.Post, "/api/fishing-trips",
            owner.AccessToken, CreateTripRequest("Duplicate"));
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CreateTripAsync(client, other.AccessToken, "Other")).IsActive.Should().BeTrue();
        using var planned = await Put(edit with { EndTime = DateTime.UtcNow.AddDays(1) });
        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var invalid = await Put(edit with { EndTime = edit.StartTime });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var ended = await Put(edit with { IsActive = false });
        ended.EnsureSuccessStatusCode();
        using var legacy = await Put(new { edit.Name, edit.StartTime });
        legacy.EnsureSuccessStatusCode();
        var saved = (await GetTripsAsync(client, owner.AccessToken)).Single();
        saved.IsActive.Should().BeFalse();
        saved.EndTime.Should().BeNull();
        using var corrected = await Put(edit with { EndTime = edit.StartTime.AddMinutes(10) });
        corrected.EnsureSuccessStatusCode();
        (await CreateTripAsync(client, owner.AccessToken, "Next")).IsActive.Should().BeTrue();
    }

    /// <summary>A lost create reply can be recovered without overwriting the first trip.</summary>
    [Fact]
    public async Task ReplayTrip_ReturnsOriginalForOwner()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var client = scenario.Client;
        var owner = await RegisterAndLoginAsync(client, "owner@example.com");
        var clientCreateId = Guid.NewGuid();
        var startTime = DateTime.UtcNow.AddHours(-1);
        Task<HttpResponseMessage> Post(string name) => SendAuthorizedJsonAsync(
            client, HttpMethod.Post, "/api/fishing-trips", owner.AccessToken,
            new { name, startTime, clientCreateId });

        using var lost = await Post("Original");
        lost.EnsureSuccessStatusCode();
        using var replay = await Post("Retry");
        replay.EnsureSuccessStatusCode();
        var trip = (await GetTripsAsync(client, owner.AccessToken)).Should().ContainSingle().Subject;
        trip.Name.Should().Be("Original");
        trip.ClientCreateId.Should().Be(clientCreateId);
        trip.Id.Should().NotBe(clientCreateId);
        (await replay.Content.ReadFromJsonAsync<FishingTripResponse>(TestContext.Current.CancellationToken)).Should().Be(trip);
    }

    /// <summary>Private names must contain at least one visible letter in any supported script.</summary>
    [Fact]
    public async Task PrivateName_RejectsFillersWithoutSavingAndAcceptsVisibleNames()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var client = scenario.Client;
        var owner = await RegisterAndLoginAsync(client, "private-names@example.com");
        const string path = "/api/custom-species";
        var ct = TestContext.Current.CancellationToken;
        foreach (var name in new[] { "\u3164", "-\uffa0!", "\u115f\u1160" })
        {
            using var invalid = await SendAuthorizedJsonAsync(client, HttpMethod.Post, path, owner.AccessToken,
                new CustomSpeciesDto(Guid.NewGuid(), name));
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        using var list = await SendAuthorizedAsync(client, HttpMethod.Get, path, owner.AccessToken);
        (await list.Content.ReadFromJsonAsync<List<CustomSpeciesDto>>(ct)).Should().BeEmpty();
        foreach (var name in new[] { "Gädda", "魚" })
        {
            var choice = new CustomSpeciesDto(Guid.NewGuid(), name);
            using var saved = await SendAuthorizedJsonAsync(client, HttpMethod.Post, path, owner.AccessToken, choice);
            (await saved.Content.ReadFromJsonAsync<CustomSpeciesDto>(ct)).Should().Be(choice);
        }
    }

    /// <summary>Private names are immutable, owner-only and never looked up by label.</summary>
    [Fact]
    public async Task PrivateSpecies_RejectsForeignReadsReplaysAndAttachments()
    {
        var socket = Environment.GetEnvironmentVariable("CATCHLOGR_TRIP_TEST_SOCKET");
        using var factory = new CatchlogrApiFactory(postgresSocket: socket);
        await factory.InitializeAsync(TestContext.Current.CancellationToken);
        using var client = factory.CreateClient();
        var (owner, other, trip) = await CreateOwnedTripScenarioAsync(client, $"private-{Guid.NewGuid():N}");
        var second = await CreateTripAsync(client, other.AccessToken, "Other");
        const string path = "/api/custom-species";
        var id = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        Task<HttpResponseMessage> Post(string token, string name) =>
            SendAuthorizedJsonAsync(client, HttpMethod.Post, path, token, new { id, name });
        (await client.GetAsync(path, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Post(owner.AccessToken, "  ... ")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Post(owner.AccessToken, "  gös ")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Post(owner.AccessToken, "gös")).EnsureSuccessStatusCode();
        (await Post(owner.AccessToken, "changed")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Post(other.AccessToken, "changed")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var denied = await SendAuthorizedAsync(client, HttpMethod.Get, $"{path}/{id}", other.AccessToken);
        denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var list = await SendAuthorizedAsync(client, HttpMethod.Get, path, other.AccessToken);
        (await list.Content.ReadAsStringAsync(ct)).Should().Be("[]");

        var caughtAt = DateTime.UtcNow.AddMinutes(-1);
        var body = new { species = "spoof", customSpeciesId = id, caughtAt };
        var nested = $"/api/fishing-trips/{second.Id}/catches";
        using var attach = await SendAuthorizedJsonAsync(client, HttpMethod.Post, nested, other.AccessToken, body);
        attach.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var plain = await SendAuthorizedJsonAsync(client, HttpMethod.Post, nested, other.AccessToken,
            new { species = "old", caughtAt });
        var fish = (await plain.Content.ReadFromJsonAsync<CatchResponse>(ct))!;
        using var update = await SendAuthorizedJsonAsync(client, HttpMethod.Put, $"/api/catches/{fish.Id}", other.AccessToken, body);
        update.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var ownPath = $"/api/fishing-trips/{trip.Id}/catches";
        using var both = await SendAuthorizedJsonAsync(client, HttpMethod.Post, ownPath, owner.AccessToken,
            new { species = "gös", caughtAt, customSpeciesId = id, speciesId = "urn:lsid:dyntaxa.se:Taxon:206139" });
        both.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var saved = await SendAuthorizedJsonAsync(client, HttpMethod.Post, ownPath, owner.AccessToken, body);
        (await saved.Content.ReadFromJsonAsync<CatchResponse>(ct))!.Species.Should().Be("gös");
    }

    /// <summary>Only accepted identities may enter a catch. Old clients cannot silently detach one.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \t ")]
    public async Task IdentifyLegacyCatch_ProtectsOriginalAndRejectsNameIds(string? originalSpecies)
    {
        using var scenario = await ApiScenario.CreateAsync();
        var client = scenario.Client;
        var (owner, other, trip) = await CreateOwnedTripScenarioAsync(client, "species");
        var caughtAt = DateTime.UtcNow.AddMinutes(-1);
        var path = $"/api/fishing-trips/{trip.Id}/catches";
        const string species = "  löja  ";
        const string id = "urn:lsid:dyntaxa.se:Taxon:6000083";
        var ct = TestContext.Current.CancellationToken;
        using var invalid = await SendAuthorizedJsonAsync(client, HttpMethod.Post, path, owner.AccessToken,
            new { species, caughtAt, speciesId = "urn:lsid:dyntaxa.se:TaxonName:144255" });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var created = await SendAuthorizedJsonAsync(client, HttpMethod.Post, path, owner.AccessToken,
            new { species, caughtAt });
        var fish = (await created.Content.ReadFromJsonAsync<CatchResponse>(ct))!;
        fish.SpeciesId.Should().BeNull();
        var resource = $"/api/catches/{fish.Id}";
        object selection = originalSpecies is null
            ? new { species = "löja", caughtAt, speciesId = id }
            : new { species = "löja", caughtAt, speciesId = id, originalSpecies };
        using var denied = await SendAuthorizedJsonAsync(client, HttpMethod.Put, resource, other.AccessToken, selection);
        denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var identified = await SendAuthorizedJsonAsync(client, HttpMethod.Put, resource, owner.AccessToken, selection);
        identified.EnsureSuccessStatusCode();
        (await identified.Content.ReadFromJsonAsync<CatchResponse>(ct))!.Species.Should().Be("siklöja");
        using var old = await SendAuthorizedJsonAsync(client, HttpMethod.Put, resource, owner.AccessToken,
            new { species = "siklöja", caughtAt, note = "keep" });
        var edited = (await old.Content.ReadFromJsonAsync<CatchResponse>(ct))!;
        edited.SpeciesId.Should().Be(id);
        edited.OriginalSpecies.Should().Be(species);
        edited.CaughtAt.Should().Be(caughtAt);
        using var corrected = await SendAuthorizedJsonAsync(client, HttpMethod.Put, resource, owner.AccessToken,
            new { species = "löja", caughtAt, speciesId = "urn:lsid:dyntaxa.se:Taxon:206120", originalSpecies = "replacement" });
        var result = (await corrected.Content.ReadFromJsonAsync<CatchResponse>(ct))!;
        result.OriginalSpecies.Should().Be(species);
        result.SpeciesId.Should().EndWith(":206120");
        using var conflict = await SendAuthorizedJsonAsync(client, HttpMethod.Put, resource, owner.AccessToken,
            new { species = "makrill", caughtAt });
        conflict.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>Catch replay cannot change parents or access another user's trip.</summary>
    [Fact]
    public async Task ReplayCatch_RespectsParentAndAccount()
    {
        using var scenario = await ApiScenario.CreateAsync();
        var client = scenario.Client;
        var (owner, other, trip) = await CreateOwnedTripScenarioAsync(client, "replay");
        var second = await CreateTripAsync(client, owner.AccessToken, "Another trip", active: false);
        var separate = await CreateTripAsync(client, other.AccessToken, "Separate");
        var payload = new { species = "Perch", caughtAt = DateTime.UtcNow, clientCreateId = Guid.NewGuid() };
        Task<HttpResponseMessage> Post(Guid parent, string token) => SendAuthorizedJsonAsync(
            client, HttpMethod.Post, $"/api/fishing-trips/{parent}/catches", token, payload);
        var ct = TestContext.Current.CancellationToken;

        using var first = await Post(trip.Id, owner.AccessToken);
        using var retry = await Post(trip.Id, owner.AccessToken);
        var fish = await first.Content.ReadFromJsonAsync<CatchResponse>(ct);
        fish.Should().NotBeNull();
        (await retry.Content.ReadFromJsonAsync<CatchResponse>(ct)).Should().Be(fish);
        using var moved = await Post(second.Id, owner.AccessToken);
        moved.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var stolen = await Post(trip.Id, other.AccessToken);
        stolen.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var independent = await Post(separate.Id, other.AccessToken);
        independent.EnsureSuccessStatusCode();
        (await independent.Content.ReadFromJsonAsync<CatchResponse>(ct))!.Id.Should().NotBe(fish!.Id);
    }

    private static async Task<HttpResponseMessage> RegisterAsync(
        HttpClient client,
        string email)
        => await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, Password));

    private static async Task<AccessTokenResponse> RegisterAndLoginAsync(
        HttpClient client,
        string email)
    {
        using var registration = await RegisterAsync(client, email);
        registration.EnsureSuccessStatusCode();
        return await LoginAsync(client, email);
    }

    private static async Task<AccessTokenResponse> LoginAsync(
        HttpClient client,
        string email,
        string password = Password)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/auth/login?useCookies=false",
            new LoginRequest(email, password));
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AccessTokenResponse>()
            ?? throw new InvalidOperationException("Login returned no token pair.");
    }

    private static async Task<FishingTripResponse> CreateTripAsync(
        HttpClient client,
        string accessToken,
        string name, bool? active = null)
    {
        using var response = await SendAuthorizedJsonAsync(
            client,
            HttpMethod.Post,
            "/api/fishing-trips",
            accessToken,
            CreateTripRequest(name) with { IsActive = active });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<FishingTripResponse>()
            ?? throw new InvalidOperationException("Trip creation returned no trip.");
    }

    private static async Task<List<FishingTripResponse>> GetTripsAsync(
        HttpClient client,
        string accessToken)
    {
        using var response = await SendAuthorizedAsync(
            client,
            HttpMethod.Get,
            "/api/fishing-trips",
            accessToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<FishingTripResponse>>() ?? [];
    }

    private static async Task<CatchResponse> CreateCatchAsync(
        HttpClient client,
        string accessToken,
        Guid tripId)
    {
        using var response = await SendAuthorizedJsonAsync(
            client,
            HttpMethod.Post,
            $"/api/fishing-trips/{tripId:D}/catches",
            accessToken,
            CreateCatchRequest());
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CatchResponse>()
            ?? throw new InvalidOperationException("Catch creation returned no catch.");
    }

    private static async Task<PhotoUploadResponse> UploadPhotoAsync(
        HttpClient client,
        string accessToken,
        Guid catchId)
    {
        using var response = await SendPhotoUploadAsync(
            client,
            accessToken,
            catchId);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PhotoUploadResponse>()
            ?? throw new InvalidOperationException("Photo upload returned no metadata.");
    }

    private static async Task<HttpResponseMessage> SendPhotoUploadAsync(
        HttpClient client,
        string? accessToken,
        Guid catchId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/catches/{catchId:D}/photos");
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                accessToken);
        }

        using var form = new MultipartFormDataContent();
        using var image = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(image, "file", "catch.jpg");
        request.Content = form;
        return await client.SendAsync(
            request,
            TestContext.Current.CancellationToken);
    }

    private static async Task<OwnedTripScenario> CreateOwnedTripScenarioAsync(
        HttpClient client,
        string suffix)
    {
        var userA = await RegisterAndLoginAsync(
            client,
            $"a-{suffix}@example.com");
        var userB = await RegisterAndLoginAsync(
            client,
            $"b-{suffix}@example.com");
        var trip = await CreateTripAsync(client, userA.AccessToken, "Owned trip");
        return new OwnedTripScenario(userA, userB, trip);
    }

    private static Task<HttpResponseMessage> SendAuthorizedAsync(
        HttpClient client,
        HttpMethod method,
        string uri,
        string accessToken)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            accessToken);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> SendAuthorizedJsonAsync<T>(
        HttpClient client,
        HttpMethod method,
        string uri,
        string accessToken,
        T content)
    {
        var request = new HttpRequestMessage(method, uri)
        {
            Content = JsonContent.Create(content)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            accessToken);
        return client.SendAsync(request);
    }

    private static CreateFishingTripRequest CreateTripRequest(string name)
        => new(
            name,
            "Test lake",
            null,
            null,
            58.0,
            13.0,
            DateTime.UtcNow.AddHours(-1),
            null,
            null);

    private static UpdateFishingTripRequest CreateUpdateTripRequest(string name)
        => new(
            name,
            "Test lake",
            null,
            null,
            58.0,
            13.0,
            DateTime.UtcNow.AddHours(-1),
            null,
            null);

    private static CreateCatchRequest CreateCatchRequest()
        => new(
            "Pike",
            null,
            null,
            null,
            null,
            DateTime.UtcNow,
            null,
            null,
            null,
            null);

    private sealed record OwnedTripScenario(
        AccessTokenResponse UserA,
        AccessTokenResponse UserB,
        FishingTripResponse Trip);

    private sealed class ApiScenario : IDisposable
    {
        private ApiScenario(
            CatchlogrApiFactory factory,
            HttpClient client)
        {
            Factory = factory;
            Client = client;
        }

        public CatchlogrApiFactory Factory { get; }

        public HttpClient Client { get; }

        public static async Task<ApiScenario> CreateAsync(
            TimeSpan? bearerTokenLifetime = null,
            bool requireConfirmedEmail = false)
        {
            var factory = new CatchlogrApiFactory(
                bearerTokenLifetime,
                requireConfirmedEmail);
            await factory.InitializeAsync();
            return new ApiScenario(factory, factory.CreateClient());
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
        }
    }
}
