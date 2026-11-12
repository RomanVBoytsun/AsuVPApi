using AsuVPApi.Abstractions;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;

namespace AsuVPApi.Authentication;

internal sealed class BearerTokenHandler : DelegatingHandler
{
    private readonly ITokenProvider _tokens;
    private readonly ILogger<BearerTokenHandler> _logger;

    public BearerTokenHandler(ITokenProvider tokens, ILogger<BearerTokenHandler> logger)
    {
        _tokens = tokens;
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", await _tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false));

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // Never replay unsafe requests: the caller must decide whether retry is valid.
            // The next request will use a fresh token.
            _logger.LogWarning("401 from {Uri}; token invalidated (request not replayed)", request.RequestUri);
            await _tokens.InvalidateAsync(cancellationToken).ConfigureAwait(false);
        }

        return response;
    }
}
