using Google.Apis.Sheets.v4;
using Google.Apis.Sheets.v4.Data;

namespace GetSkipper.Core;

/// <summary>
/// Reconciles the primary sheet with the set of test IDs discovered during a test run.
/// <list type="bullet">
///   <item>Appends rows for test IDs that are not yet in the sheet (with empty <c>disabledUntil</c>).</item>
///   <item>Deletes rows for test IDs that are in the sheet but no longer discovered, when
///   <c>SKIPPER_SYNC_ALLOW_DELETE=true</c> (default: <c>false</c>).</item>
///   <item>Never modifies reference sheets.</item>
/// </list>
/// </summary>
public sealed class SheetsWriter(SkipperConfig config, SheetsService service)
{
    /// <summary>For unit-testing only — reads the SKIPPER_SYNC_ALLOW_DELETE env var.</summary>
    internal static bool ReadAllowDeleteForTest()
    {
        var raw = Environment.GetEnvironmentVariable("SKIPPER_SYNC_ALLOW_DELETE") ?? string.Empty;
        return string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            || raw.Trim() == "1";
    }

    /// <summary>For unit-testing only — replaces the sheet read.</summary>
    internal Func<CancellationToken, Task<FetchAllResult>>? FetchOverride { get; init; }

    /// <summary>
    /// Reconciles the spreadsheet with <paramref name="discoveredTestIds"/>.
    /// Should be called once, after all tests have run.
    ///
    /// <para>The sheet is read once to decide whether anything must change and read again right
    /// before writing, so appended ids and deleted row indexes come from fresh data. Run sync from
    /// a single job: this narrows the race, it does not remove it.</para>
    /// </summary>
    public async Task SyncAsync(IEnumerable<string> discoveredTestIds, CancellationToken ct = default)
    {
        var discoveredList = discoveredTestIds.ToList();

        // First pass only decides whether there is anything to do.
        var first = await PlanAsync(discoveredList, announce: true, ct);
        if (first.RowsToDelete.Count == 0 && first.ToAdd.Count == 0)
            return;

        // Another job (matrix shard, parallel workflow) may have changed the sheet since that
        // read: re-read and recompute before writing.
        var plan = await PlanAsync(discoveredList, announce: false, ct);
        var spreadsheetId = config.SpreadsheetId;
        var toAdd = plan.ToAdd;
        var testIdColIdx = plan.TestIdColIdx;

        if (plan.RowsToDelete.Count > 0)
        {
            var deleteRequests = plan.RowsToDelete.Select(rowIdx => new Request
            {
                DeleteDimension = new DeleteDimensionRequest
                {
                    Range = new DimensionRange
                    {
                        SheetId = plan.SheetId,
                        Dimension = "ROWS",
                        StartIndex = rowIdx,     // 0-based, inclusive
                        EndIndex = rowIdx + 1,   // exclusive
                    }
                }
            }).ToList();

            var batchDelete = new BatchUpdateSpreadsheetRequest { Requests = deleteRequests };
            await service.Spreadsheets.BatchUpdate(batchDelete, spreadsheetId).ExecuteAsync(ct);
            SkipperLogger.Log($"Sync: deleted {deleteRequests.Count} stale row(s).");
        }

        // --- Append new rows ---
        if (toAdd.Count > 0)
        {
            // Build value range: one row per new test ID
            var values = toAdd.Select(id =>
            {
                // Fill columns up to testIdColIdx, put the ID, leave disabledUntil blank
                var row = new List<object>(new object[testIdColIdx + 1]);
                row[testIdColIdx] = id;
                return (IList<object>)row;
            }).ToList();

            var appendRequest = service.Spreadsheets.Values.Append(
                new ValueRange { Values = values },
                spreadsheetId,
                plan.SheetName);

            appendRequest.ValueInputOption =
                SpreadsheetsResource.ValuesResource.AppendRequest.ValueInputOptionEnum.USERENTERED;

            await appendRequest.ExecuteAsync(ct);
            SkipperLogger.Log($"Sync: appended {toAdd.Count} new test ID(s).");
        }
    }

    private sealed record SyncPlan(
        string SheetName, int SheetId, int TestIdColIdx, List<string> ToAdd, List<int> RowsToDelete);

    /// <summary>Reads the primary sheet and works out which ids to append and which rows to delete.</summary>
    private async Task<SyncPlan> PlanAsync(List<string> discoveredTestIds, bool announce, CancellationToken ct)
    {
        var fetchResult = FetchOverride is not null
            ? await FetchOverride(ct)
            : await new SheetsClient(config, writable: true).FetchAllAsync(ct);
        var primary = fetchResult.Primary;

        var header = primary.Header;
        var testIdColIdx = header.IndexOf(config.TestIdColumn);

        var existingIds = primary.Entries
            .Select(e => TestIdHelper.Normalize(e.TestId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var discovered = discoveredTestIds
            .Select(TestIdHelper.Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // New IDs, with their original casing. Entries includes the reference sheets: an id
        // listed there is not appended to the primary one.
        var listed = fetchResult.Entries
            .Select(e => TestIdHelper.Normalize(e.TestId))
            .Concat(existingIds)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toAdd = discoveredTestIds
            .Where(id => !listed.Contains(TestIdHelper.Normalize(id)))
            .DistinctBy(TestIdHelper.Normalize)
            .ToList();

        // Stale IDs: in sheet but not in discovered
        var staleNormalized = existingIds.Except(discovered).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (toAdd.Count == 0 && staleNormalized.Count == 0)
        {
            if (announce) SkipperLogger.Log("Sync: spreadsheet is already up to date.");
            return new SyncPlan(primary.SheetName, primary.SheetId, testIdColIdx, toAdd, []);
        }

        // SKIPPER_SYNC_ALLOW_DELETE (default: false) — orphaned rows are only deleted when
        // explicitly opted in, preventing accidental data loss.
        if (staleNormalized.Count > 0 && !ReadAllowDeleteForTest())
        {
            if (announce)
                SkipperLogger.Warn(
                    $"Sync: {staleNormalized.Count} orphaned row(s) would be deleted but " +
                    "SKIPPER_SYNC_ALLOW_DELETE is not set — skipping deletion. " +
                    "Set SKIPPER_SYNC_ALLOW_DELETE=true to enable.");
            staleNormalized.Clear();
        }

        var rowsToDelete = new List<int>();
        if (staleNormalized.Count > 0)
        {
            var rawRows = primary.RawRows;
            for (var i = 1; i < rawRows.Count; i++)
            {
                var row = rawRows[i];
                var cellId = testIdColIdx < row.Count
                    ? TestIdHelper.Normalize(row[testIdColIdx]?.ToString() ?? string.Empty)
                    : string.Empty;

                if (staleNormalized.Contains(cellId))
                    rowsToDelete.Add(i); // 0-based index in rawRows (row 0 = header)
            }

            // Delete in descending order so earlier indices stay valid
            rowsToDelete.Sort();
            rowsToDelete.Reverse();
        }

        return new SyncPlan(primary.SheetName, primary.SheetId, testIdColIdx, toAdd, rowsToDelete);
    }
}
