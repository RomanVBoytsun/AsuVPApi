namespace AsuVPApi.Configuration;

public sealed class AsuVPApiBuilder
{
    public Uri? BaseAddress { get; set; }
    public KeycloakOptions? Keycloak { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
    public int MaxRetryAttempts { get; set; } = 3;
    public double CircuitBreakerFailureRatio { get; set; } = 0.5;
    public TimeSpan CircuitBreakerSamplingDuration { get; set; } = TimeSpan.FromSeconds(30);
    public int CircuitBreakerMinimumThroughput { get; set; } = 10;
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
}