using AsuVPApi.Abstractions;
using AsuVPApi.Authentication;
using AsuVPApi.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace AsuVPApi.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Регистрирует типизированный API-клиент с автоматической аутентификацией через Keycloak
    /// (Client Credentials) и политиками устойчивости (retry + circuit breaker).
    /// </summary>
    public static IHttpClientBuilder AddAsuVPApi<TClient>(
        this IServiceCollection services,
        Action<AsuVPApiBuilder> configure)
        where TClient : class, IApiClient
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AsuVPApiBuilder();
        configure(options);

        if (options.BaseAddress is null)
            throw new InvalidOperationException("AsuVPApiBuilder.BaseAddress is required.");
        if (options.Keycloak is null)
            throw new InvalidOperationException("AsuVPApiBuilder.Keycloak is required.");

        var tokenProviderKey = typeof(TClient).FullName!;

        // HttpClient для самого Keycloak.
        // AddStandardResilienceHandler возвращает IHttpStandardResiliencePipelineBuilder,
        // поэтому вызываем его как statement — нужен только побочный эффект.
        var keycloakBuilder = services.AddHttpClient($"{tokenProviderKey}:keycloak");
        keycloakBuilder.AddStandardResilienceHandler(o =>
        {
            o.Retry.MaxRetryAttempts = 2;
            o.Retry.BackoffType = DelayBackoffType.Exponential;
            o.CircuitBreaker.FailureRatio = 0.5;
        });

        // Token provider — уникальный на каждый TClient (keyed)
        services.AddKeyedSingleton<ITokenProvider>(tokenProviderKey, (sp, _) =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var logger = sp.GetRequiredService<ILogger<ClientCredentialsTokenProvider>>();
            var http = factory.CreateClient($"{tokenProviderKey}:keycloak");
            return new ClientCredentialsTokenProvider(
                http,
                Options.Create(options.Keycloak),
                logger);
        });

        // Основной HTTP-клиент до АСУ.
        var clientBuilder = services
            .AddHttpClient<TClient>(c =>
            {
                c.BaseAddress = options.BaseAddress;
                c.Timeout = options.Timeout;
            })
            .AddHttpMessageHandler(sp =>
            {
                var tokens = sp.GetRequiredKeyedService<ITokenProvider>(tokenProviderKey);
                var logger = sp.GetRequiredService<ILogger<BearerTokenHandler>>();
                return new BearerTokenHandler(tokens, logger);
            });

        clientBuilder.AddStandardResilienceHandler(o =>
        {
            o.Retry.MaxRetryAttempts = options.MaxRetryAttempts;
            // Unsafe HTTP methods must not be automatically replayed after ambiguous failures.
            var shouldHandle = o.Retry.ShouldHandle;
            o.Retry.ShouldHandle = args =>
            {
                var method = args.Context.GetRequestMessage()?.Method;
                if (method == HttpMethod.Post || method == HttpMethod.Put ||
                    method == HttpMethod.Patch || method == HttpMethod.Delete ||
                    method == HttpMethod.Connect)
                    return ValueTask.FromResult(false);

                return shouldHandle(args);
            };
            o.Retry.BackoffType = DelayBackoffType.Exponential;
            o.Retry.UseJitter = true;
            o.CircuitBreaker.FailureRatio = options.CircuitBreakerFailureRatio;
            o.CircuitBreaker.SamplingDuration = options.CircuitBreakerSamplingDuration;
            o.CircuitBreaker.MinimumThroughput = options.CircuitBreakerMinimumThroughput;
            o.AttemptTimeout.Timeout = options.AttemptTimeout;
        });

        return clientBuilder;
    }
}