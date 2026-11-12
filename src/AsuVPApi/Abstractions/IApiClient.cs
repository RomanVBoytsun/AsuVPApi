namespace AsuVPApi.Abstractions;

/// <summary>Типизированный HTTP-клиент для интеграции АСУ-АСУ.</summary>
public interface IApiClient
{
    Task<TResponse> GetAsync<TResponse>(string path, CancellationToken ct = default);

    Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken ct = default);

    Task<TResponse> PutAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken ct = default);

    Task<TResponse> PatchAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken ct = default);

    Task DeleteAsync(string path, CancellationToken ct = default);

    /// <summary>Низкоуровневый метод для нестандартных запросов.</summary>
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default);
}