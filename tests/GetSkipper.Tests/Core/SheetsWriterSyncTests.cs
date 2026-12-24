using System.Net;
using GetSkipper.Core;
using GetSkipper.Core.Credentials;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Sheets.v4;
using Xunit;

namespace GetSkipper.Tests.Core;

/// <summary>Sync reads the sheet, then re-reads it right before writing (concurrent jobs).</summary>
[Collection("SkipperModeEnv")]
public sealed class SheetsWriterSyncTests : IDisposable
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = "";
            if (request.Content is not null)
            {
                await using var raw = await request.Content.ReadAsStreamAsync(ct);
                await using var plain = request.Content.Headers.ContentEncoding.Contains("gzip")
                    ? new System.IO.Compression.GZipStream(raw, System.IO.Compression.CompressionMode.Decompress)
                    : raw;
                using var reader = new StreamReader(plain);
                body = await reader.ReadToEndAsync(ct);
            }
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {body}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }

    private static SkipperConfig Config() => new()
    {
        SpreadsheetId = "id",
        Credentials = new ServiceAccountCredentials("t@t.iam.gserviceaccount.com", "k"),
    };

    private static FetchAllResult Result(SheetsService svc, params string[] ids)
    {
        IList<string> header = ["testId"];
        IList<IList<object>> rows = [[.. header], .. ids.Select(i => (IList<object>)[i])];
        var entries = ids.Select(i => new TestEntry(i, null, null)).ToList();
        return new FetchAllResult(new SheetFetchResult("S", 7, rows, header, entries), entries, svc);
    }

    private static (SheetsWriter writer, RecordingHandler handler, Func<int> reads) Make(
        params Func<SheetsService, FetchAllResult>[] results)
    {
        var handler = new RecordingHandler();
        var svc = new SheetsService(new BaseClientService.Initializer
        {
            HttpClientFactory = new FakeFactory(handler),
            ApplicationName = "test",
        });
        var n = 0;
        var writer = new SheetsWriter(Config(), svc)
        {
            FetchOverride = _ => Task.FromResult(results[Math.Min(n++, results.Length - 1)](svc)),
        };
        return (writer, handler, () => n);
    }

    public void Dispose() => Environment.SetEnvironmentVariable("SKIPPER_SYNC_ALLOW_DELETE", null);

    [Fact]
    public async Task Sync_SkipsAppend_WhenAnotherJobAddedTheId()
    {
        var (writer, handler, reads) = Make(s => Result(s), s => Result(s, "a > t"));

        await writer.SyncAsync(["a > t"]);

        Assert.Empty(handler.Requests);
        Assert.Equal(2, reads());
    }

    [Fact]
    public async Task Sync_DeletesByRowIndexOfFreshRead_WhenRowInsertedAbove()
    {
        Environment.SetEnvironmentVariable("SKIPPER_SYNC_ALLOW_DELETE", "true");
        var (writer, handler, _) = Make(s => Result(s, "a > gone"), s => Result(s, "a > keep", "a > gone"));

        await writer.SyncAsync(["a > keep"]);

        var request = Assert.Single(handler.Requests);
        Assert.Contains("\"startIndex\":2", request);
    }

    [Fact]
    public async Task Sync_ReadsOnce_WhenUpToDate()
    {
        var (writer, handler, reads) = Make(s => Result(s, "a > t"));

        await writer.SyncAsync(["a > t"]);

        Assert.Empty(handler.Requests);
        Assert.Equal(1, reads());
    }
}
