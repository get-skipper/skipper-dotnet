using System.Text.Json;
using GetSkipper.Core;
using GetSkipper.Core.Credentials;
using Xunit;

namespace GetSkipper.Tests.Core;

/// <summary>
/// Tests for SKIPPER_FAIL_OPEN, SKIPPER_CACHE_TTL, and SKIPPER_SYNC_ALLOW_DELETE behaviour.
/// These tests exercise the env-var driven safety features via <see cref="SkipperResolver.FromJson"/>
/// and direct inspection of the local cache file.
/// </summary>
[Collection("SkipperModeEnv")]
public sealed class SafetyTrinityTests : IDisposable
{
    private readonly string _cacheFile;

    public SafetyTrinityTests()
    {
        _cacheFile = Path.Combine(Path.GetTempPath(), $"skipper-test-cache-{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        if (File.Exists(_cacheFile)) File.Delete(_cacheFile);
        Environment.SetEnvironmentVariable("SKIPPER_FAIL_OPEN", null);
        Environment.SetEnvironmentVariable("SKIPPER_CACHE_TTL", null);
        Environment.SetEnvironmentVariable("SKIPPER_SYNC_ALLOW_DELETE", null);
    }

    private static SkipperConfig MakeConfig() => new()
    {
        SpreadsheetId = "fake-id",
        Credentials = new ServiceAccountCredentials("test@test.iam.gserviceaccount.com", "fake-key"),
    };

    // ── SKIPPER_CACHE_TTL: local cache written / read ─────────────────────

    [Fact]
    public void LocalCacheFile_WrittenAfterSuccessfulInit()
    {
        // Arrange: use FromJson to simulate a successful fetch result.
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("O");
        var resolver = SkipperResolver.FromJson(
            $$"""{"tests/foo.cs > foo > bar": "{{future}}"}""", MakeConfig());
        resolver.LocalCacheFile = _cacheFile;

        // Act: write cache manually (mirrors what InitializeAsync does internally).
        resolver.WriteLocalCacheForTest();

        // Assert
        Assert.True(File.Exists(_cacheFile), "Local cache file should have been created.");
        var json = File.ReadAllText(_cacheFile);
        Assert.Contains("tests/foo.cs > foo > bar", json);
    }

    [Fact]
    public void LocalCache_RestoredWhenWithinTtl()
    {
        // Pre-write a fresh cache file.
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("O");
        var payload = new
        {
            key = SkipperResolver.CacheKey(MakeConfig()),
            writtenAtUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ttlSeconds = 300,
            entries = new Dictionary<string, string?> { ["tests/foo.cs > foo > bar"] = future },
        };
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(payload));

        Environment.SetEnvironmentVariable("SKIPPER_CACHE_TTL", "300");

        var resolver = new SkipperResolver(MakeConfig()) { LocalCacheFile = _cacheFile };
        var restored = resolver.TryReadLocalCacheForTest(300);

        Assert.True(restored, "Cache within TTL should be loaded.");
    }

    [Fact]
    public void LocalCache_RejectedForAnotherSheetOrWithoutKey()
    {
        var payload = new
        {
            key = SkipperResolver.CacheKey(MakeConfig()),
            writtenAtUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ttlSeconds = 300,
            entries = new Dictionary<string, string?> { ["a > b"] = null },
        };
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(payload));

        foreach (var other in new[]
        {
            new SkipperConfig { SpreadsheetId = "fake-id", Credentials = MakeConfig().Credentials, SheetName = "B" },
            new SkipperConfig { SpreadsheetId = "other", Credentials = MakeConfig().Credentials },
            new SkipperConfig { SpreadsheetId = "fake-id", Credentials = MakeConfig().Credentials, ReferenceSheets = ["shared"] },
        })
        {
            var resolver = new SkipperResolver(other) { LocalCacheFile = _cacheFile };
            Assert.False(resolver.TryReadLocalCacheForTest(300), "Cache for another config must be a miss.");
        }

        var same = new SkipperResolver(MakeConfig()) { LocalCacheFile = _cacheFile };
        Assert.True(same.TryReadLocalCacheForTest(300));

        // Old file without a key.
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(new
        {
            writtenAtUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ttlSeconds = 300,
            entries = new Dictionary<string, string?>(),
        }));
        Assert.False(same.TryReadLocalCacheForTest(300), "Old cache without a key must be a miss.");
    }

    [Fact]
    public void LocalCache_RejectedWhenExpired()
    {
        // Write a cache that is older than the TTL.
        var past = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600; // 10 minutes ago
        var payload = new
        {
            key = SkipperResolver.CacheKey(MakeConfig()),
            writtenAtUtcUnix = past,
            ttlSeconds = 300,
            entries = new Dictionary<string, string?>(),
        };
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(payload));

        var resolver = new SkipperResolver(MakeConfig()) { LocalCacheFile = _cacheFile };
        var restored = resolver.TryReadLocalCacheForTest(300);

        Assert.False(restored, "Expired cache should not be loaded.");
    }

    [Fact]
    public async Task InitializeAsync_ApiFails_UsesLocalCacheEvenWithFailOpenFalse()
    {
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("O");
        var payload = new
        {
            key = SkipperResolver.CacheKey(MakeConfig()),
            writtenAtUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ttlSeconds = 300,
            entries = new Dictionary<string, string?> { ["tests/foo.cs > foo > bar"] = future },
        };
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(payload));
        Environment.SetEnvironmentVariable("SKIPPER_FAIL_OPEN", "false");

        // "fake-key" is not a valid private key, so the API call fails.
        var resolver = new SkipperResolver(MakeConfig()) { LocalCacheFile = _cacheFile };
        await resolver.InitializeAsync();

        Assert.False(resolver.IsTestEnabled("tests/foo.cs > foo > bar"));
    }

    [Fact]
    public async Task InitializeAsync_ApiFails_NoCache_FailOpenFalse_Throws()
    {
        Environment.SetEnvironmentVariable("SKIPPER_FAIL_OPEN", "false");
        var resolver = new SkipperResolver(MakeConfig()) { LocalCacheFile = _cacheFile };
        await Assert.ThrowsAnyAsync<Exception>(() => resolver.InitializeAsync());
    }

    // ── SKIPPER_FAIL_OPEN (behaviour is integration-level; env var reading tested here) ──

    [Theory]
    [InlineData(null, true)]    // default
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("FALSE", false)]
    public void ReadBoolEnv_SkipperFailOpen_ParsedCorrectly(string? value, bool expected)
    {
        Environment.SetEnvironmentVariable("SKIPPER_FAIL_OPEN", value);
        Assert.Equal(expected, SkipperResolver.ReadFailOpenForTest());
    }

    // ── SKIPPER_SYNC_ALLOW_DELETE ──────────────────────────────────────────

    [Theory]
    [InlineData(null, false)]   // default: do NOT delete
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("TRUE", true)]
    public void SkipperSyncAllowDelete_ParsedCorrectly(string? value, bool expected)
    {
        Environment.SetEnvironmentVariable("SKIPPER_SYNC_ALLOW_DELETE", value);
        Assert.Equal(expected, SheetsWriter.ReadAllowDeleteForTest());
    }
}
