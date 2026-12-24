using System.Net;
using GetSkipper.Core;
using Google.Apis.Http;
using Xunit;

namespace GetSkipper.Tests.Core;

public sealed class ReadRetryHandlerTests
{
    private sealed class Server(params int[] statuses) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var status = Calls < statuses.Length ? statuses[Calls] : 200;
            Calls++;
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3));
            return Task.FromResult(response);
        }
    }

    [Fact]
    public void Delay_HonoursRetryAfterElseBacksOff()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), ReadRetryHandler.Delay(0, TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.FromSeconds(60), ReadRetryHandler.Delay(0, TimeSpan.FromHours(1)));
        Assert.InRange(ReadRetryHandler.Delay(2, null).TotalMilliseconds, 2000, 4000);
    }

    [Theory]
    [InlineData("GET", new[] { 429, 429 }, 3, 200)]
    [InlineData("GET", new[] { 503, 503, 503, 503, 503 }, 4, 503)]
    [InlineData("GET", new[] { 403 }, 1, 403)]
    [InlineData("POST", new[] { 429 }, 1, 429)]
    public async Task RetriesOnlyReadsOnTransientStatuses(string method, int[] statuses, int calls, int final)
    {
        var server = new Server(statuses);
        var delays = new List<TimeSpan>();
        var handler = new ConfigurableMessageHandler(server) { NumTries = ReadRetryHandler.Attempts };
        handler.AddUnsuccessfulResponseHandler(new ReadRetryHandler((wait, _) =>
        {
            delays.Add(wait);
            return Task.CompletedTask;
        }));

        using var client = new HttpClient(handler);
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "http://sheets.test/"));

        Assert.Equal(final, (int)response.StatusCode);
        Assert.Equal(calls, server.Calls);
        Assert.Equal(calls - 1, delays.Count);
        Assert.All(delays, wait => Assert.Equal(TimeSpan.FromSeconds(3), wait));
    }
}
