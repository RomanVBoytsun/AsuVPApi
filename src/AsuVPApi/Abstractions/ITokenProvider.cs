namespace AsuVPApi.Abstractions;

/// <summary>
/// Поставщик access-токена Keycloak (Client Credentials).
/// </summary>
public interface ITokenProvider
{
    /// <summary>Возвращает действующий токен, при необходимости — обновляет.</summary>
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>Сбрасывает кеш токена (используется при получении 401).</summary>
    ValueTask InvalidateAsync(CancellationToken cancellationToken = default);
}