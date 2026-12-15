using GetSkipper.Core;
using GetSkipper.Core.Credentials;
using Google.Apis.Sheets.v4;
using Xunit;

namespace GetSkipper.Tests.Core;

// Not parallel-safe with tests that set SKIPPER_MODE: keep env changes inside one collection.
[Collection("SkipperModeEnv")]
public sealed class SheetsClientScopeTests
{
    private static SkipperConfig Config() => new()
    {
        SpreadsheetId = "fake-id",
        Credentials = new ServiceAccountCredentials("test@test.iam.gserviceaccount.com", "fake-key"),
    };

    private static string ScopeWithMode(string? mode, bool? writable = null)
    {
        var saved = Environment.GetEnvironmentVariable("SKIPPER_MODE");
        try
        {
            Environment.SetEnvironmentVariable("SKIPPER_MODE", mode);
            return new SheetsClient(Config(), writable).Scope;
        }
        finally
        {
            Environment.SetEnvironmentVariable("SKIPPER_MODE", saved);
        }
    }

    [Fact]
    public void ReadOnlyByDefault() =>
        Assert.Equal(SheetsService.Scope.SpreadsheetsReadonly, ScopeWithMode(null));

    [Fact]
    public void FullScopeInSyncMode() =>
        Assert.Equal(SheetsService.Scope.Spreadsheets, ScopeWithMode("sync"));

    [Fact]
    public void ExplicitWritableOverridesMode() =>
        Assert.Equal(SheetsService.Scope.Spreadsheets, ScopeWithMode(null, writable: true));

    [Fact]
    public async Task AccessToken_ReplacesTheServiceAccountKey()
    {
        var saved = Environment.GetEnvironmentVariable("SKIPPER_ACCESS_TOKEN");
        try
        {
            var noKey = new SkipperConfig { SpreadsheetId = "fake-id", Credentials = new Base64Credentials("") };

            Environment.SetEnvironmentVariable("SKIPPER_ACCESS_TOKEN", "tok");
            using var service = await new SheetsClient(noKey).BuildServiceAsync();
            Assert.NotNull(service);

            Environment.SetEnvironmentVariable("SKIPPER_ACCESS_TOKEN", null);
            await Assert.ThrowsAnyAsync<Exception>(() => new SheetsClient(noKey).BuildServiceAsync());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SKIPPER_ACCESS_TOKEN", saved);
        }
    }
}
