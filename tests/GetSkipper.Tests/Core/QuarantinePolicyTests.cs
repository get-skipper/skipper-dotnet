using GetSkipper.Core;
using System.Text.Json;
using Xunit;

namespace GetSkipper.Tests.Core;

public class QuarantinePolicyTests
{
    /// <summary>The instant a test disabled through today + <paramref name="days"/> runs again.</summary>
    private static string EnabledAt(int days) =>
        new DateTimeOffset(DateTime.UtcNow.Date.AddDays(days + 1), TimeSpan.Zero).ToString("O");

    [Fact]
    public void ReportListsExpiredToday()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["a"] = EnabledAt(2),
            ["today"] = EnabledAt(-1),
            ["old"] = EnabledAt(-40),
        });
        var resolver = SkipperResolver.FromJson(json, new SkipperConfig { SpreadsheetId = "x", Credentials = null! });

        var report = new SkipperReporter(resolver).GenerateReport("does-not-exist.json");

        Assert.Equal(["today"], report.ExpiredToday);
        Assert.Null(report.Source);
    }

    [Fact]
    public void OptionalColumnsAreReadWhenPresent()
    {
        List<IList<object>> rows = [["testId", "owner"], ["a", " ann "], ["b"]];

        var entries = SheetsClient.ParseEntries("s", rows, ["testId", "owner"], 0, "disabledUntil");

        Assert.Equal(["ann", null], entries.Select(e => e.Owner));
        Assert.All(entries, e => Assert.Null(e.Reason));
    }
}
