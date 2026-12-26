using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Sheets.v4;

namespace GetSkipper.Core;

/// <summary>Result of fetching a single sheet tab.</summary>
public sealed class SheetFetchResult(
    string sheetName,
    int sheetId,
    IList<IList<object>> rawRows,
    IList<string> header,
    IList<TestEntry> entries)
{
    public string SheetName { get; } = sheetName;
    public int SheetId { get; } = sheetId;
    public IList<IList<object>> RawRows { get; } = rawRows;
    public IList<string> Header { get; } = header;
    public IList<TestEntry> Entries { get; } = entries;
}

/// <summary>
/// Combined result of fetching the primary sheet and all reference sheets.
/// The <see cref="Entries"/> collection is deduplicated: when the same test ID appears
/// in multiple sheets, the most restrictive (latest) <c>disabledUntil</c> date wins.
/// </summary>
public sealed class FetchAllResult(
    SheetFetchResult primary,
    IList<TestEntry> entries,
    SheetsService service)
{
    public SheetFetchResult Primary { get; } = primary;

    /// <summary>Merged, deduplicated entries from all sheets.</summary>
    public IList<TestEntry> Entries { get; } = entries;

    /// <summary>
    /// Authenticated <see cref="SheetsService"/> instance.
    /// Reused by <see cref="SheetsWriter"/> to avoid re-authenticating.
    /// </summary>
    public SheetsService Service { get; } = service;
}

/// <summary>
/// Reads test entries from Google Sheets using a service account.
/// </summary>
/// <param name="config">The Skipper configuration.</param>
/// <param name="writable">
/// Request the full read/write scope. Defaults to <c>SKIPPER_MODE=sync</c>; read-only runs
/// only need a Viewer share and request <c>spreadsheets.readonly</c>.
/// </param>
public sealed class SheetsClient(SkipperConfig config, bool? writable = null)
{
    private readonly bool _writable = writable ?? SkipperModeExtensions.FromEnvironment() == SkipperMode.Sync;

    internal string Scope => _writable ? SheetsService.Scope.Spreadsheets : SheetsService.Scope.SpreadsheetsReadonly;

    private static readonly Regex DateRe = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    /// <summary>For unit-testing only — replaces the Google service.</summary>
    internal SheetsService? ServiceOverride { get; init; }

    /// <summary>Fetches the primary sheet and all reference sheets, then merges the results.</summary>
    public async Task<FetchAllResult> FetchAllAsync(CancellationToken ct = default)
    {
        var service = ServiceOverride ?? await BuildServiceAsync(ct);
        var spreadsheetId = config.SpreadsheetId;

        SkipperLogger.Log($"Fetching spreadsheet metadata for {spreadsheetId}");

        var metaRequest = service.Spreadsheets.Get(spreadsheetId);
        var meta = await metaRequest.ExecuteAsync(ct);

        var sheetIdByName = meta.Sheets
            .Where(s => s.Properties?.Title != null)
            .ToDictionary(
                s => s.Properties.Title,
                s => (int)(s.Properties.SheetId ?? 0));

        var primaryName = config.SheetName
            ?? meta.Sheets.FirstOrDefault()?.Properties?.Title
            ?? "Sheet1";

        if (!sheetIdByName.TryGetValue(primaryName, out var primarySheetId))
            throw new InvalidOperationException(
                $"[skipper] Sheet \"{primaryName}\" not found. Available sheets: {string.Join(", ", sheetIdByName.Keys)}");

        SkipperLogger.Log($"Fetching primary sheet \"{primaryName}\"");
        var primary = await FetchSheetAsync(service, primaryName, primarySheetId, ct);

        var referenceEntries = new List<TestEntry>();
        foreach (var refName in config.ReferenceSheets)
        {
            if (!sheetIdByName.TryGetValue(refName, out var refSheetId))
            {
                SkipperLogger.Warn($"Reference sheet \"{refName}\" not found — skipping.");
                continue;
            }
            SkipperLogger.Log($"Fetching reference sheet \"{refName}\"");
            var refResult = await FetchSheetAsync(service, refName, refSheetId, ct);
            referenceEntries.AddRange(refResult.Entries);
        }

        // Merge: most restrictive (latest) disabledUntil wins
        var merged = new Dictionary<string, TestEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in primary.Entries.Concat(referenceEntries))
        {
            var key = TestIdHelper.Normalize(entry.TestId);
            if (!merged.TryGetValue(key, out var existing))
            {
                merged[key] = entry;
            }
            else if (entry.DisabledUntil.HasValue)
            {
                if (!existing.DisabledUntil.HasValue || entry.DisabledUntil > existing.DisabledUntil)
                    merged[key] = entry;
            }
        }

        SkipperLogger.Log($"Loaded {merged.Count} test entries total.");
        return new FetchAllResult(primary, [.. merged.Values], service);
    }

    private async Task<SheetFetchResult> FetchSheetAsync(
        SheetsService service, string sheetName, int sheetId, CancellationToken ct)
    {
        var spreadsheetId = config.SpreadsheetId;
        var testIdCol = config.TestIdColumn;
        var disabledUntilCol = config.DisabledUntilColumn;

        var request = service.Spreadsheets.Values.Get(spreadsheetId, sheetName);
        var response = await request.ExecuteAsync(ct);

        var rawRows = response.Values ?? [];
        if (rawRows.Count == 0)
            return new SheetFetchResult(sheetName, sheetId, rawRows, [], []);

        var header = rawRows[0]
            .Select(h => h?.ToString()?.Trim() ?? string.Empty)
            .ToList();

        var testIdIdx = header.IndexOf(testIdCol);
        if (testIdIdx < 0)
            throw new InvalidOperationException(
                $"[skipper] Column \"{testIdCol}\" not found in sheet \"{sheetName}\". Found: {string.Join(", ", header)}");

        var entries = ParseEntries(sheetName, rawRows, header, testIdIdx, disabledUntilCol,
            config.OwnerColumn, config.IssueColumn, config.ReasonColumn);

        SkipperLogger.Log($"Sheet \"{sheetName}\": {entries.Count} entries parsed.");
        return new SheetFetchResult(sheetName, sheetId, rawRows, header, entries);
    }

    /// <summary>
    /// Parses the data rows (header in row 0) into entries. A row with a malformed
    /// <c>disabledUntil</c> is kept as enabled and reported with an always-printed warning.
    /// </summary>
    internal static List<TestEntry> ParseEntries(
        string sheetName, IList<IList<object>> rawRows, IList<string> header, int testIdIdx, string disabledUntilCol,
        string ownerCol = "owner", string issueCol = "issue", string reasonCol = "reason")
    {
        int ownerIdx = header.IndexOf(ownerCol), issueIdx = header.IndexOf(issueCol), reasonIdx = header.IndexOf(reasonCol);
        var disabledUntilIdx = header.IndexOf(disabledUntilCol);
        var notesIdx = header.IndexOf("notes");

        var entries = new List<TestEntry>();
        for (var i = 1; i < rawRows.Count; i++)
        {
            var row = rawRows[i];

            var testId = testIdIdx < row.Count
                ? row[testIdIdx]?.ToString()?.Trim()
                : null;

            if (string.IsNullOrEmpty(testId)) continue;

            DateTimeOffset? disabledUntil = null;
            if (disabledUntilIdx >= 0 && disabledUntilIdx < row.Count)
            {
                var raw = row[disabledUntilIdx]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(raw))
                {
                    try
                    {
                        disabledUntil = ParseDisabledUntil(raw, i + 1, sheetName);
                    }
                    catch (Exception ex) when (ex is ArgumentException or FormatException)
                    {
                        // FormatException: matches YYYY-MM-DD but is not a real date (e.g. 2026-13-45).
                        // Keep the row as enabled (so sync does not re-add it) and never let one
                        // bad cell poison the whole load. Always printed: it changes which tests run.
                        var reason = ex is ArgumentException
                            ? ex.Message
                            : $"[skipper] Row {i + 1} in \"{sheetName}\": invalid disabledUntil \"{raw}\". Use YYYY-MM-DD.";
                        SkipperLogger.Alert($"{reason} The test \"{testId}\" is not quarantined.");
                    }
                }
            }

            var notes = notesIdx >= 0 && notesIdx < row.Count
                ? row[notesIdx]?.ToString()
                : null;

            string? Cell(int index)
            {
                var value = index >= 0 && index < row.Count ? row[index]?.ToString()?.Trim() : null;
                return string.IsNullOrEmpty(value) ? null : value;
            }

            entries.Add(new TestEntry(testId, disabledUntil, notes, Cell(ownerIdx), Cell(issueIdx), Cell(reasonIdx)));
        }

        return entries;
    }

    /// <summary>
    /// Parses a <c>disabledUntil</c> string, enforcing YYYY-MM-DD format and UTC pinning.
    /// Throws <see cref="ArgumentException"/> for any value that does not match the format.
    /// Returns midnight of the day <em>after</em> the given date in UTC, so a test disabled
    /// until <c>2026-04-01</c> re-enables at <c>2026-04-02T00:00:00Z</c> on every CI runner.
    /// </summary>
    internal static DateTimeOffset ParseDisabledUntil(string raw, int rowNum, string sheetName)
    {
        if (!DateRe.IsMatch(raw))
            throw new ArgumentException(
                $"[skipper] Row {rowNum} in \"{sheetName}\": invalid disabledUntil \"{raw}\". Use YYYY-MM-DD.");

        var date = DateTime.ParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        // "Disabled until" means through end of that calendar day UTC.
        // Return midnight of the following day so the comparison is simply UtcNow < disabledUntil.
        return new DateTimeOffset(date.AddDays(1), TimeSpan.Zero);
    }

    internal async Task<SheetsService> BuildServiceAsync(CancellationToken ct = default)
    {
        GoogleCredential credential;
        var token = Environment.GetEnvironmentVariable("SKIPPER_ACCESS_TOKEN");
        if (!string.IsNullOrEmpty(token))
        {
            // A pre-issued token (e.g. GitHub OIDC + Workload Identity Federation) replaces the
            // service-account key; it carries its own scope.
            credential = GoogleCredential.FromAccessToken(token);
        }
        else
        {
            var credDict = config.Credentials.Resolve();
            var credJson = JsonSerializer.Serialize(credDict);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(credJson));

            credential = (await CredentialFactory.FromStreamAsync<ServiceAccountCredential>(stream, ct)).ToGoogleCredential();
            credential = credential.CreateScoped(Scope);
        }

        var service = new SheetsService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "skipper-dotnet",
            // The library's default policy also repeats writes on 503.
            DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
        });
        service.HttpClient.MessageHandler.NumTries = ReadRetryHandler.Attempts;
        service.HttpClient.MessageHandler.AddUnsuccessfulResponseHandler(new ReadRetryHandler());
        return service;
    }
}
