using System.Net;
using System.Text;
using System.Text.Json;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Sheets.v4;
using GetSkipper.Core;
using Xunit;

namespace GetSkipper.Tests.Core;

/// <summary>Runs conformance/cases.json, shared by every Skipper port (master copy: get-skipper/skipper).</summary>
[Collection("SkipperModeEnv")]
public sealed class ConformanceTests : IDisposable
{
    private static readonly string[] Env = ["SKIPPER_CACHE_TTL", "SKIPPER_FAIL_OPEN", "SKIPPER_SYNC_ALLOW_DELETE"];

    private readonly Dictionary<string, string?> _saved = Env.ToDictionary(n => n, Environment.GetEnvironmentVariable);
    private readonly string _cache = Path.GetTempFileName();
    private readonly FakeSheets _fake = new();

    public void Dispose()
    {
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
        File.Delete(_cache);
    }

    private static JsonElement Cases()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "conformance", "cases.json")))
            dir = dir.Parent ?? throw new FileNotFoundException("conformance/cases.json");
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "conformance", "cases.json"))).RootElement;
    }

    private static List<string> Strings(JsonElement e) => e.EnumerateArray().Select(v => v.GetString()!).ToList();

    private static List<string[]> Pairs(JsonElement e) => e.EnumerateArray().Select(r => Strings(r).ToArray()).ToList();

    private static List<string[]> Blank(JsonElement ids) => Strings(ids).Select(id => new[] { id, "" }).ToList();

    private static List<string[]> Rows(List<string[]> data) => [["testId", "disabledUntil"], .. data];

    private static string? Iso(DateTimeOffset? value) => value?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static SkipperConfig Config(string sheet = "primary", params string[] references) =>
        new() { SpreadsheetId = "sheet-id", Credentials = null!, SheetName = sheet, ReferenceSheets = references };

    private SheetsClient Client(SkipperConfig config) => new(config) { ServiceOverride = _fake.Service() };

    private SkipperResolver Resolver(SkipperConfig config) => new(config, Client(config)) { LocalCacheFile = _cache };

    [Fact]
    public void Normalize()
    {
        foreach (var c in Cases().GetProperty("normalize").EnumerateArray())
            Assert.Equal(c.GetProperty("expected").GetString(), TestIdHelper.Normalize(c.GetProperty("input").GetString()!));
    }

    [Fact]
    public async Task Dates()
    {
        foreach (var c in Cases().GetProperty("dates").EnumerateArray())
        {
            var cell = c.GetProperty("cell").GetString()!;
            _fake.Tabs = new() { ["primary"] = Rows([["a > t", cell]]) };
            var result = await Client(Config()).FetchAllAsync();
            Assert.Equal((cell, c.GetProperty("expected").GetString()), (cell, Iso(result.Entries[0].DisabledUntil)));
        }
    }

    [Fact]
    public async Task Merge()
    {
        foreach (var c in Cases().GetProperty("merge").EnumerateArray())
        {
            _fake.Tabs = new() { ["primary"] = Rows(Pairs(c.GetProperty("primary"))) };
            var references = c.GetProperty("references").EnumerateArray().Select((rows, i) =>
            {
                _fake.Tabs[$"ref{i}"] = Rows(Pairs(rows));
                return $"ref{i}";
            }).ToArray();

            var result = await Client(Config("primary", references)).FetchAllAsync();

            var got = result.Entries.ToDictionary(e => TestIdHelper.Normalize(e.TestId), e => Iso(e.DisabledUntil));
            var expected = c.GetProperty("expected").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.Equal(expected.OrderBy(p => p.Key), got.OrderBy(p => p.Key));
        }
    }

    [Fact]
    public async Task Fallback()
    {
        foreach (var c in Cases().GetProperty("fallback").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var state = c.GetProperty("cache").GetString();
            _fake.Down = false;
            _fake.Tabs = new() { ["primary"] = Rows([["a > t", "2999-01-01"]]) };
            _fake.Tabs["other"] = _fake.Tabs["primary"];
            File.Delete(_cache);
            Environment.SetEnvironmentVariable("SKIPPER_CACHE_TTL", "300");
            Environment.SetEnvironmentVariable("SKIPPER_FAIL_OPEN", c.GetProperty("failOpen").GetBoolean() ? "true" : "false");
            if (state != "none")
            {
                await Resolver(Config(state == "other-config" ? "other" : "primary")).InitializeAsync();
                if (state == "expired")
                {
                    var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(_cache))!;
                    data["WrittenAtUtcUnix"] = 0;
                    File.WriteAllText(_cache, data.ToJsonString());
                }
            }

            _fake.Down = c.GetProperty("fetch").GetString() == "error";
            var resolver = Resolver(Config());
            if (c.GetProperty("source").GetString() == "error")
            {
                await Assert.ThrowsAnyAsync<Exception>(() => resolver.InitializeAsync());
                continue;
            }

            await resolver.InitializeAsync();
            Assert.Equal((name, c.GetProperty("source").GetString()), (name, resolver.Source));
            Assert.Equal((name, c.GetProperty("enabled").GetBoolean()), (name, resolver.IsTestEnabled("a > t")));
        }
    }

    [Fact]
    public async Task Sync()
    {
        foreach (var c in Cases().GetProperty("sync").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            _fake.Tabs = new()
            {
                ["primary"] = Rows(Blank(c.GetProperty("primary"))),
                ["reference"] = Rows(Blank(c.GetProperty("reference"))),
            };
            _fake.Deleted.Clear();
            _fake.Appended.Clear();
            Environment.SetEnvironmentVariable(
                "SKIPPER_SYNC_ALLOW_DELETE", c.GetProperty("allowDelete").GetBoolean() ? "true" : "false");
            var config = Config("primary", "reference");
            var writer = new SheetsWriter(config, _fake.Service()) { FetchOverride = Client(config).FetchAllAsync };

            await writer.SyncAsync(Strings(c.GetProperty("discovered")));

            var deleted = c.GetProperty("deletedRows").EnumerateArray().Select(v => v.GetInt32()).ToList();
            Assert.Equal((name, string.Join(",", deleted)), (name, string.Join(",", _fake.Deleted)));
            Assert.Equal((name, string.Join(",", Strings(c.GetProperty("appended")))), (name, string.Join(",", _fake.Appended)));
        }
    }

    /// <summary>Answers the Sheets REST calls: tab name → rows, header included.</summary>
    private sealed class FakeSheets : HttpMessageHandler
    {
        public Dictionary<string, List<string[]>> Tabs = new();
        public bool Down;
        public readonly List<int> Deleted = [];
        public readonly List<string> Appended = [];

        public SheetsService Service() => new(new BaseClientService.Initializer
        {
            HttpClientFactory = new Factory(this),
            GZipEnabled = false,
            DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("API down");
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            object reply = new { };
            if (request.Method == HttpMethod.Post)
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
                if (path.EndsWith(":append", StringComparison.Ordinal))
                {
                    Appended.AddRange(body.GetProperty("values").EnumerateArray().Select(row => row[0].GetString()!));
                }
                else
                {
                    Deleted.AddRange(body.GetProperty("requests").EnumerateArray().Select(r =>
                        r.GetProperty("deleteDimension").GetProperty("range").GetProperty("startIndex").GetInt32()));
                }
            }
            else if (path.Contains("/values/", StringComparison.Ordinal))
            {
                reply = new { values = Tabs[path[(path.LastIndexOf('/') + 1)..]] };
            }
            else
            {
                reply = new { sheets = Tabs.Keys.Select((title, sheetId) => new { properties = new { title, sheetId } }) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(reply), Encoding.UTF8, "application/json"),
            };
        }

        private sealed class Factory(HttpMessageHandler handler) : HttpClientFactory
        {
            protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
        }
    }
}
