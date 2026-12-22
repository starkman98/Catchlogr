using Catchlogr.Mobile.Core.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Catchlogr.Contracts.AuthenticationDTOs;

namespace Catchlogr.Mobile.Core.Services.Authentication;

/// <summary>
/// Uses the Catchlogr Identity API and secure token storage to manage authentication.
/// </summary>
public sealed class AuthenticationService : IAuthenticationService
{
    private static readonly TimeSpan ExpirationSafetyWindow = TimeSpan.FromMinutes(1);

    private readonly HttpClient _httpClient;
    private readonly ITokenStore _tokenStore;
    private readonly TimeProvider _timeProvider;
    private readonly AccountSession _session;

    /// <summary>Initializes a new authentication service.</summary>
    /// <param name="httpClient">The client configured for the Catchlogr API.</param>
    /// <param name="tokenStore">The secure authentication-session store.</param>
    /// <param name="timeProvider">The source of current UTC time.</param>
    /// <param name="session">The shared backend session.</param>
    public AuthenticationService(
        HttpClient httpClient,
        ITokenStore tokenStore,
        TimeProvider timeProvider,
        AccountSession? session = null)
    {
        _httpClient = httpClient;
        _tokenStore = tokenStore;
        _timeProvider = timeProvider;
        _session = session ?? new();
    }

    /// <inheritdoc/>
    public async Task RegisterAsync(string email, string password, CancellationToken ct = default)
    {
        ValidateCredentials(email, password);

        using var response = await _httpClient.PostAsJsonAsync(
            "api/auth/register",
            new RegisterRequest(email.Trim(), password),
            ct);

        await EnsurePasswordResponseAsync(response, ct);
    }

    /// <inheritdoc/>
    public async Task ResendConfirmationEmailAsync(
        string email,
        CancellationToken ct = default)
    {
        ValidateEmail(email);

        using var response = await _httpClient.PostAsJsonAsync(
            "api/auth/resendConfirmationEmail",
            new ResendConfirmationEmailRequest(email.Trim()),
            ct);

        response.EnsureSuccessStatusCode();
    }

    /// <inheritdoc/>
    public async Task ForgotPasswordAsync(
        string email,
        CancellationToken ct = default)
    {
        ValidateEmail(email);

        using var response = await _httpClient.PostAsJsonAsync(
            "api/auth/forgotPassword",
            new ForgotPasswordRequest(email.Trim()),
            ct);

        response.EnsureSuccessStatusCode();
    }

    /// <inheritdoc/>
    public async Task ResetPasswordAsync(
        string email,
        string resetCode,
        string newPassword,
        CancellationToken ct = default)
    {
        ValidateEmail(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(resetCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPassword);

        using var response = await _httpClient.PostAsJsonAsync(
            "api/auth/resetPassword",
            new ResetPasswordRequest(
                email.Trim(),
                resetCode.Trim(),
                newPassword),
            ct);

        await EnsurePasswordResponseAsync(response, ct);
    }

    /// <inheritdoc/>
    public async Task<CurrentUserResponse> LoginAsync(
        string email,
        string password,
        CancellationToken ct = default)
    {
        ValidateCredentials(email, password);

        using var response = await _httpClient.PostAsJsonAsync(
            "api/auth/login?useCookies=false",
            new LoginRequest(email.Trim(), password),
            ct);

        response.EnsureSuccessStatusCode();
        var tokens = await ReadTokensAsync(response, ct);

        await _session.Credentials.WaitAsync(ct);
        try
        {
            _tokenStore.Clear();
            await SaveTokensAsync(tokens);
            return await GetCurrentUserWithTokenAsync(tokens.AccessToken, ct);
        }
        catch
        {
            _tokenStore.Clear();
            throw;
        }
        finally
        {
            _session.Credentials.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<string?> GetValidAccessTokenAsync(CancellationToken ct = default)
    {
        await _session.Credentials.WaitAsync(ct);
        try
        {
            await CheckSyncOwnerAsync();

            var accessToken = await GetUsableAccessTokenAsync();
            if (accessToken is not null)
                return accessToken;

            var refreshToken = await _tokenStore.GetRefreshTokenAsync();
            if (string.IsNullOrWhiteSpace(refreshToken))
                return ExpireSession();

            using var response = await _httpClient.PostAsJsonAsync(
                "api/auth/refresh",
                new RefreshTokenRequest(refreshToken),
                ct);

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
                return ExpireSession();

            response.EnsureSuccessStatusCode();
            var tokens = await ReadTokensAsync(response, ct);

            try
            {
                await SaveTokensAsync(tokens);
                return tokens.AccessToken;
            }
            catch
            {
                _tokenStore.Clear();
                throw;
            }
        }
        finally
        {
            _session.Credentials.Release();
        }
    }

    private async Task CheckSyncOwnerAsync()
    {
        if (_session.SyncUser is not Guid owner) return;
        var current = await _tokenStore.GetCurrentUserIdAsync();
        if (current is null)
            throw new HttpRequestException("Sign in required.", null, HttpStatusCode.Unauthorized);
        if (owner != current)
            throw new OperationCanceledException("The signed-in user changed.");
    }

    private string? ExpireSession()
    {
        _tokenStore.Clear();
        if (_session.SyncUser is not null)
            throw new HttpRequestException("Sign in required.", null, HttpStatusCode.Unauthorized);
        return null;
    }

    private async Task<string?> GetUsableAccessTokenAsync()
    {
        var accessToken = await _tokenStore.GetAccessTokenAsync();
        var expiresAtUtc = await _tokenStore.GetAccessTokenExpiresAtUtcAsync();

        return !string.IsNullOrWhiteSpace(accessToken) &&
               expiresAtUtc > _timeProvider.GetUtcNow().Add(ExpirationSafetyWindow)
            ? accessToken
            : null;
    }

    /// <inheritdoc/>
    public async Task<CurrentUserResponse?> GetCurrentUserAsync(CancellationToken ct = default)
    {
        var accessToken = await GetValidAccessTokenAsync(ct);
        if (accessToken is null)
        {
            return null;
        }

        try
        {
            return await GetCurrentUserWithTokenAsync(accessToken, ct);
        }
        catch (HttpRequestException exception)
            when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            _tokenStore.Clear();
            return null;
        }
    }

    /// <inheritdoc/>
    public void Logout() => _tokenStore.Clear();

    private async Task<CurrentUserResponse> GetCurrentUserWithTokenAsync(
        string accessToken,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var user = await response.Content.ReadFromJsonAsync<CurrentUserResponse>(ct)
            ?? throw new InvalidOperationException(
                "The authentication API returned an empty user response.");

        await _tokenStore.SaveCurrentUserAsync(user.Id, user.Email);
        return user;
    }

    private async Task SaveTokensAsync(AccessTokenResponse tokens)
    {
        if (tokens.ExpiresIn <= 0)
        {
            throw new InvalidOperationException(
                "The authentication API returned an invalid token lifetime.");
        }

        var expiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(tokens.ExpiresIn);
        await _tokenStore.SaveTokensAsync(
            tokens.AccessToken,
            tokens.RefreshToken,
            expiresAtUtc);
    }

    private static async Task<AccessTokenResponse> ReadTokensAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        return await response.Content.ReadFromJsonAsync<AccessTokenResponse>(ct)
            ?? throw new InvalidOperationException(
                "The authentication API returned an empty token response.");
    }

    private static async Task EnsurePasswordResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var codes = PasswordValidationErrors.Read(await response.Content.ReadAsStringAsync(ct));
            if (codes.Count > 0)
                throw new PasswordValidationException(codes);
        }
        response.EnsureSuccessStatusCode();
    }

    private static void ValidateCredentials(string email, string password)
    {
        ValidateEmail(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
    }

    private static void ValidateEmail(string email)
        => ArgumentException.ThrowIfNullOrWhiteSpace(email);
}
