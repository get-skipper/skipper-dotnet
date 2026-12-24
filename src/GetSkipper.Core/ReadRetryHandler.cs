using Google.Apis.Http;

namespace GetSkipper.Core;

/// <summary>
/// Retries Sheets reads on quota and transient server errors. Only GET is retried: repeating an
/// append or a row deletion could corrupt the sheet.
/// </summary>
internal sealed class ReadRetryHandler(Func<TimeSpan, CancellationToken, Task>? delay = null)
    : IHttpUnsuccessfulResponseHandler
{
    internal const int Attempts = 4;

    private static readonly int[] Statuses = [429, 500, 502, 503, 504];

    public async Task<bool> HandleResponseAsync(HandleUnsuccessfulResponseArgs args)
    {
        var status = (int)args.Response.StatusCode;
        if (!args.SupportsRetry || args.Request.Method != HttpMethod.Get || !Statuses.Contains(status))
            return false;

        var wait = Delay(args.CurrentFailedTry - 1, args.Response.Headers.RetryAfter?.Delta);
        SkipperLogger.Log(
            $"Sheets API returned {status}; retry {args.CurrentFailedTry}/{args.TotalTries - 1} in {wait.TotalMilliseconds:F0}ms");
        await (delay ?? Task.Delay)(wait, args.CancellationToken);
        return true;
    }

    /// <summary>Wait before retry number <paramref name="retry"/> (from 0): Retry-After, else 0.5s, 1s, 2s plus jitter.</summary>
    internal static TimeSpan Delay(int retry, TimeSpan? retryAfter)
    {
        // shortcut: only the delta-seconds form of Retry-After; the date form falls back to backoff.
        if (retryAfter is { TotalSeconds: > 0 } wait)
            return TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, 60));
        return TimeSpan.FromMilliseconds(500 * (1 << retry) * (1 + Random.Shared.NextDouble()));
    }
}
