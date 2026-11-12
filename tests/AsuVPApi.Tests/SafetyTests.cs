using AsuVPApi.Authentication;
using AsuVPApi.Abstractions;
using AsuVPApi.Http;
using AsuVPApi.Sample.Data;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using Xunit;

namespace AsuVPApi.Tests;

public class SafetyTests
{
    [Fact]
    public void SameReading_RejectsReusedIdWithDifferentValue()
    {
        var id = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow;
        var first = new TelemetryRecord { Id = id, MeterId = "meter-1", Timestamp = time, Value = 1.5 };
        var repeat = new TelemetryRecord { Id = id, MeterId = "meter-1", Timestamp = time, Value = 1.5 };
        Assert.True(Program.SameReading(first, repeat));
        repeat.Value = 3.5;
        Assert.False(Program.SameReading(first, repeat));
    }

    [Fact]
    public async Task BearerHandler_DoesNotReplayPostOn401()
    {
        var transport = new TestTransport(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var handler = new BearerTokenHandler(new StubTokens(), NullLogger<BearerTokenHandler>.Instance)
        { InnerHandler = transport };
        using var client = new HttpClient(handler);
        using var result = await client.PostAsync("https://localhost/test", new StringContent("data"));
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task TypedClient_RejectsEmptyJsonResponse()
    {
        using var client = new HttpClient(new TestTransport(_ =>
            new HttpResponseMessage(HttpStatusCode.NoContent)));
        var api = new DefaultApiClient(client);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetAsync<object>("https://localhost/test"));
    }

    private sealed class StubTokens : ITokenProvider
    {
        public ValueTask<string> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult("token");
        public ValueTask InvalidateAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class TestTransport : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public int Calls { get; private set; }
        public TestTransport(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_respond(request));
        }
    }
}
