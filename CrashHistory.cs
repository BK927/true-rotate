using System.Diagnostics.Eventing.Reader;

namespace TrueRotate;

/// <summary>
/// TrueRotate's crash and hang records from the Windows Application event log.
/// Windows Error Reporting and the .NET runtime write these even for crashes that
/// bypass our own handlers (native fail-fast, stack overflow), with the faulting
/// module or the managed stack. Read locally only: shown in "Copy diagnostics" and
/// used for the "stopped unexpectedly" notice at the next launch.
/// </summary>
internal static class CrashHistory
{
    public sealed record Entry(DateTime TimeUtc, string Source, int EventId, string Message)
    {
        /// <summary>
        /// .NET Runtime 1023 is a launch failure (e.g. missing runtime) before any of
        /// our code ran, not a running app that stopped; diagnostics still list it.
        /// </summary>
        public bool IsUnexpectedStop => !(Source == ".NET Runtime" && EventId == 1023);
    }

    // Application Error 1000 = crash, Application Hang 1002 = killed while hung,
    // .NET Runtime 1023/1025/1026 = launch failure / fail-fast / unhandled exception.
    private const string Query =
        "*[System[Provider[@Name='Application Error' or @Name='Application Hang' or @Name='.NET Runtime']" +
        " and (Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= {0}]]]";

    private const int MaxScanned = 500;   // other apps' .NET errors share the log; bound the scan

    private static readonly string LastCheckPath = Path.Combine(Log.Dir, "last-crash-check.txt");

    /// <summary>Newest first; empty if the log can't be read.</summary>
    public static IReadOnlyList<Entry> Recent(TimeSpan window, int max = 10)
    {
        var result = new List<Entry>();
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName,
                string.Format(Query, (long)window.TotalMilliseconds)) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            int scanned = 0;
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    if (++scanned > MaxScanned || result.Count >= max) break;
                    if (!IsOurs(record)) continue;
                    result.Add(new Entry(
                        record.TimeCreated?.ToUniversalTime() ?? DateTime.MinValue,
                        record.ProviderName, record.Id, Describe(record)));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Crash history unavailable: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// The newest unexpected stop since the previous launch, or null. Records this launch
    /// as checked. The first launch with no record only sets the baseline, so crashes from
    /// before this feature existed are not reported.
    /// </summary>
    public static Entry? SinceLastLaunch()
    {
        DateTime? last = ReadLastCheck();
        var recent = Recent(TimeSpan.FromDays(30));
        WriteLastCheck(DateTime.UtcNow);
        if (last is null) return null;
        return recent.FirstOrDefault(e => e.IsUnexpectedStop && e.TimeUtc > last);
    }

    // The app name is a property of its own for Application Error/Hang and part of the
    // single text property for .NET Runtime events.
    private static bool IsOurs(EventRecord record)
    {
        foreach (var p in record.Properties)
            if (p.Value is string s && s.Contains("TrueRotate.exe", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string Describe(EventRecord record)
    {
        try
        {
            string? text = record.FormatDescription();
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        catch { /* provider message table missing — fall back to raw properties */ }
        return string.Join(" | ", record.Properties.Select(p => p.Value?.ToString()));
    }

    private static DateTime? ReadLastCheck()
    {
        try
        {
            if (File.Exists(LastCheckPath) &&
                DateTime.TryParse(File.ReadAllText(LastCheckPath), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t))
                return t.ToUniversalTime();
        }
        catch { /* treated as first launch */ }
        return null;
    }

    private static void WriteLastCheck(DateTime utc)
    {
        try
        {
            Directory.CreateDirectory(Log.Dir);
            File.WriteAllText(LastCheckPath, utc.ToString("o"));
        }
        catch { /* best-effort */ }
    }
}
