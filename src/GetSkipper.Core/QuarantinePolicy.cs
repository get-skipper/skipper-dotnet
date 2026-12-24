namespace GetSkipper.Core;

/// <summary><c>SKIPPER_STALE_DAYS</c> and <c>SKIPPER_MAX_QUARANTINE_DAYS</c>.</summary>
internal static class QuarantinePolicy
{
    /// <summary>A positive whole number, or null when unset or invalid.</summary>
    internal static int? Days(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(raw)) return null;
        if (int.TryParse(raw, System.Globalization.NumberStyles.None, null, out var days) && days > 0) return days;
        SkipperLogger.Alert($"[skipper] {name} must be a positive whole number; ignoring \"{raw}\".");
        return null;
    }

    /// <summary>
    /// Warns about dates further ahead than <c>SKIPPER_MAX_QUARANTINE_DAYS</c>, or throws when
    /// <c>SKIPPER_MAX_QUARANTINE_FAIL</c> is <c>true</c>.
    /// </summary>
    /// <param name="entries">testId → instant the test is enabled again.</param>
    internal static void CheckMaxQuarantine(IEnumerable<KeyValuePair<string, string?>> entries)
    {
        if (Days("SKIPPER_MAX_QUARANTINE_DAYS") is not { } limit) return;

        var today = DateTime.UtcNow.Date;
        // The stored instant is midnight after the last disabled day.
        var tooLong = entries
            .Where(e => DateTimeOffset.TryParse(e.Value, out var until)
                        && (until.UtcDateTime.Date - today).Days - 1 > limit)
            .Select(e => e.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (tooLong.Count == 0) return;

        var message = $"[skipper] {tooLong.Count} test(s) disabled for more than {limit} days " +
                      $"(SKIPPER_MAX_QUARANTINE_DAYS): {string.Join(", ", tooLong)}";
        if (Environment.GetEnvironmentVariable("SKIPPER_MAX_QUARANTINE_FAIL") == "true")
            throw new InvalidDataException(message);
        SkipperLogger.Alert(message);
    }
}
