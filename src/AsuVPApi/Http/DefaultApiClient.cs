using AsuVPApi.Abstractions;
using AsuVPApi.Errors;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace AsuVPApi.Http;

public sealed class DefaultApiClient : IApiClient
{
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json;

    public DefaultApiClient(HttpClient http)
    {
        _http = http;
        _json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    }

    public async Task<TResponse> GetAsync<TResponse>(string path, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(path, ct).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: _json),
        };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task<TResponse> PutAsync<TRequest, TResponse>(
        string path, TRequest body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = JsonContent.Create(body, options: _json),
        };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task<TResponse> PatchAsync<TRequest, TResponse>(
        string path, TRequest body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, path)
        {
            Content = JsonContent.Create(body, options: _json),
        };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync(path, ct).ConfigureAwait(false);
        await ThrowIfErrorAsync(response, ct).ConfigureAwait(false);
    }

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
        => _http.SendAsync(request, ct);

    private async Task<TResponse> ReadAsync<TResponse>(HttpResponseMessage response, CancellationToken ct)
    {
        await ThrowIfErrorAsync(response, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NoContent
            || response.Content is null || response.Content.Headers.ContentLength == 0)
            throw new InvalidDataException("API returned an empty response where JSON was expected.");

        var result = await response.Content
            .ReadFromJsonAsync<TResponse>(_json, ct).ConfigureAwait(false);
        return result ?? throw new InvalidDataException("API returned JSON null where a response was expected.");
    }

    private static async Task ThrowIfErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        // Bound the diagnostic body size to prevent untrusted upstream responses from exhausting memory.
        string? body = null;
        if (response.Content is not null)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (buffer.Length < 16 * 1024)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, 16 * 1024 - buffer.Length)), ct).ConfigureAwait(false);
                if (read == 0) break;
                buffer.Write(chunk, 0, read);
            }
            body = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        throw ApiException.FromResponse(response, body);
    }
}