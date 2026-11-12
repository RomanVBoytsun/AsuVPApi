using AsuVPApi.Abstractions;
using AsuVPApi.Configuration;
using AsuVPApi.Errors;
using Duende.IdentityModel.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net;

namespace AsuVPApi.Authentication;

internal sealed class ClientCredentialsTokenProvider : ITokenProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly KeycloakOptions _options;
    private readonly ILogger<ClientCredentialsTokenProvider> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private volatile string? _cachedToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public ClientCredentialsTokenProvider(
        HttpClient http,
        IOptions<KeycloakOptions> options,
        ILogger<ClientCredentialsTokenProvider> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        if (TryGetCached(out var token)) return token;

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(out token)) return token;

            var request = BuildTokenRequest();
            var response = await _http
                .RequestClientCredentialsTokenAsync(request, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsError)
            {
                _logger.LogError(
                    "Keycloak token request failed: {Error} - {Description}",
                    response.Error, response.ErrorDescription);
                throw new ApiException(
                    $"Keycloak token request failed: {response.Error} {response.ErrorDescription}".Trim(),
                    HttpStatusCode.Unauthorized,
                    "TOKEN",
                    request.Address!);
            }

            _cachedToken = response.AccessToken
                ?? throw new ApiException(
                    "Keycloak returned empty access_token",
                    HttpStatusCode.Unauthorized, "TOKEN", request.Address!);

            _expiresAt = DateTimeOffset.UtcNow
                .AddSeconds(response.ExpiresIn)
                .Subtract(_options.RefreshSkew);

            _logger.LogDebug("Obtained Keycloak token, valid until {ExpiresAt:o}", _expiresAt);
            return _cachedToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask InvalidateAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cachedToken = null;
            _expiresAt = DateTimeOffset.MinValue;
        }
        finally { _lock.Release(); }
    }

    private bool TryGetCached(out string token)
    {
        if (_cachedToken is { } cached && DateTimeOffset.UtcNow < _expiresAt)
        {
            token = cached;
            return true;
        }
        token = string.Empty;
        return false;
    }

    private ClientCredentialsTokenRequest BuildTokenRequest()
    {
        var address = _options.TokenEndpointOverride
            ?? $"{_options.BaseUrl.TrimEnd('/')}/realms/{_options.Realm}/protocol/openid-connect/token";

        return new ClientCredentialsTokenRequest
        {
            Address = address,
            ClientId = _options.ClientId,
            ClientSecret = _options.ClientSecret,
            Scope = _options.Scope,
        };
    }

    public void Dispose() => _lock.Dispose();
}