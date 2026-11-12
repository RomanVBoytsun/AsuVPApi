namespace AsuVPApi.Configuration;

public sealed class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    /// <summary>Базовый URL Keycloak, например https://keycloak.contour.local</summary>
    public string BaseUrl { get; set; } = default!;

    /// <summary>Realm, например asu-integration</summary>
    public string Realm { get; set; } = default!;

    /// <summary>Client ID вызывающей АСУ</summary>
    public string ClientId { get; set; } = default!;

    /// <summary>Client Secret (в закрытом контуре хранить в секрет-хранилище!)</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Опциональный scope (например "asu.integration")</summary>
    public string? Scope { get; set; }

    /// <summary>Запас времени до истечения токена, когда запускается обновление</summary>
    public TimeSpan RefreshSkew { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Переопределение endpoint получения токена (для закрытого контура без discovery)</summary>
    public string? TokenEndpointOverride { get; set; }
}