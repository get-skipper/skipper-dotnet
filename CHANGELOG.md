# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.5.0] - 2026-12-24

### Fixed

- Sync appends new test IDs as discovered; it used to write them lowercased.
- Sync no longer appends to the primary sheet a test ID that is already listed in a reference sheet.

### Added

- The report shows where the skip list came from (`source`), includes the optional `owner`, `issue` and `reason` columns of suppressed tests, and adds `expiredToday` and `stale` (`SKIPPER_STALE_DAYS`).
- `SKIPPER_MAX_QUARANTINE_DAYS` / `SKIPPER_MAX_QUARANTINE_FAIL` limit how long a test can be quarantined.
- Sheets reads are retried up to 3 times on 429, 500, 502, 503 and 504, honouring `Retry-After`, otherwise with exponential backoff and jitter; each retry is logged with `SKIPPER_DEBUG`. Writes are no longer retried at all (the Google client used to repeat them on 503).

### Changed

- Reqnroll/SpecFlow reads `GOOGLE_CREDS_B64`, the name used by every other port. `SKIPPER_CREDENTIALS_BASE64` still works as a deprecated alias.

## [1.4.1] - 2026-12-23

### Changed

- Updated NuGet dependencies to the latest minor/patch releases (NUnit, xUnit v3,
  Reqnroll, Playwright, Moq, System.Text.Json) and CI actions.

## [1.4.0] - 2026-12-15

### Added

- **`SKIPPER_ACCESS_TOKEN`**: a pre-issued OAuth access token (e.g. from GitHub OIDC + Workload Identity Federation) replaces the service-account key, so CI needs no stored credential. The xUnit, NUnit and SpecFlow config builders accept it without a key. See the README.

## [1.3.4] - 2026-12-15

### Security

- Read-only runs request the `spreadsheets.readonly` scope: the full `spreadsheets` scope is requested only when `SKIPPER_MODE=sync` (and always by `SheetsWriter`). A Viewer share is enough for read-only mode (#10).

## [1.3.3] - 2026-12-15

### Fixed

- A `disabledUntil` that looks like `YYYY-MM-DD` but is not a real date (e.g. `2026-13-45`) is now handled like any other malformed cell instead of failing the whole load (#8).

## [1.3.2] - 2026-12-15

### Fixed

- A malformed `disabledUntil` no longer disables quarantine for the whole suite: the bad row is kept as enabled and an always-printed warning names the row and sheet; valid rows still apply (#8).
- The local cache (`.skipper-cache.json`) is keyed by spreadsheet, sheet and reference sheets; a cache for another configuration, or an old file without a key, is ignored (#9).
- Sync re-reads the sheet right before writing and recomputes the ids to append and the row indexes to delete, so a concurrent change no longer duplicates or deletes the wrong row (#12). Run sync from a single job.

## [1.3.1] - 2026-11-11

### Changed

- Packages are published to NuGet.org with Trusted Publishing (OIDC) instead of an API key. 1.3.0 was never published to NuGet; 1.3.1 contains the same changes.

## [1.3.0] - 2026-11-11

### Fixed

- Cache fallback and fail-open warnings are now always printed to stderr (not only with `SKIPPER_DEBUG`) and include the underlying error (#6).
- With `SKIPPER_FAIL_OPEN=false` the local cache is now still used when the API fails; only the "run all tests" fallback is disabled, matching the other SDKs (#6).
- xUnit: the testId no longer uses the absolute, machine-specific `SourceInformation.FileName`; it is always derived from the namespace, like NUnit and MSTest (#7).
- Removed the duplicated `[skipper]` prefix from some warnings.

## [1.2.0] - 2026-05-03

### Added

- **Quarantine Report**: automated reporting at the end of each test run showing test suppression metrics.
  - `skipper-report.json`: machine-readable report with all metrics.
  - GitHub Actions summary: markdown output to `GITHUB_STEP_SUMMARY` (or stdout fallback).
  - Metrics tracked: currently suppressed tests, tests expiring this week, tests re-enabled since last run, quarantine-days of debt.
  - Works with all test frameworks (xUnit, NUnit, MSTest) without configuration.

## [1.1.0] - 2026-04-10

### Added

- **`SKIPPER_FAIL_OPEN`** environment variable: when set to `true`, Skipper skips all tests if it cannot reach the Google Sheets backend (fail-open mode). Defaults to `false` (fail-closed).
- **`SKIPPER_CACHE_TTL`** environment variable: controls how long (in seconds) the local cache of the sheet is considered valid before a refresh is triggered.
- **`SKIPPER_SYNC_ALLOW_DELETE`** environment variable: when set to `true`, allows the sync step to delete rows from the sheet that no longer correspond to any known test.
- MIT LICENSE file.

### Fixed

- Date parsing for `disabledUntil` is now strictly UTC-pinned to avoid timezone-dependent behaviour across different CI environments.
- JSON serialization uses `UnsafeRelaxedJsonEscaping` and an explicit null check to prevent encoding issues with test names containing special characters.

## [1.0.0] - 2026-03-01

### Added

- Initial release with support for xUnit, NUnit, MSTest, Playwright, and SpecFlow.
- Google Sheets backend integration via `SKIPPER_CREDENTIALS`, `SKIPPER_SPREADSHEET_ID`, and `SKIPPER_SHEET_NAME`.
- `SKIPPER_SHEET_NAME` environment variable to override the default sheet name.
- Fail-open behaviour when Skipper is not configured (xUnit adapter).
- Backslash normalisation in test IDs for cross-platform consistency.
