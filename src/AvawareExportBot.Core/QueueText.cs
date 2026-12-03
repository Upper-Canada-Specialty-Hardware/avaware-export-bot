using System.Globalization;

namespace AvawareExportBot.Core;

/// <summary>
/// The queue tab's info line: what is waiting, which scan the list comes from, and when the next scan is due.
/// A full walk of the root takes a while, so the line always says how old the list is rather than leaving it to guess.
/// </summary>
public static class QueueText
{
    /// <param name="snap">The controller's snapshot the list was loaded with.</param>
    /// <param name="shown">How many pending rows the list shows (it is capped).</param>
    /// <param name="utcNow">The current time, in UTC.</param>
    /// <param name="zone">The zone times are shown in (the machine's local zone in the app).</param>
    /// <param name="culture">The culture numbers and times are formatted with.</param>
    public static string Describe(ControllerSnapshot snap, int shown, DateTime utcNow, TimeZoneInfo zone, CultureInfo culture)
    {
        // The count comes from the snapshot and the list from a later query, and a running scan commits rows in between,
        // so the list can hold more than the count: never say nothing is waiting above rows, nor "700 of 200".
        var total = Math.Max(snap.Counts.Pending, shown);
        var queue = total == 0
            ? "Nothing waiting."
            : string.Format(culture, "Showing newest {0:N0} of {1:N0} pending.", shown, total);
        return queue + "  " + ScanPart(snap, utcNow, zone, culture);
    }

    private static string ScanPart(ControllerSnapshot snap, DateTime utcNow, TimeZoneInfo zone, CultureInfo culture)
    {
        DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        string Time(DateTime utc) => Local(utc).ToString("t", culture);
        string Stamp(DateTime utc) => Local(utc).ToString("g", culture);
        // A time alone reads as today, so a moment on another day shows its date as well.
        string TimeOrStamp(DateTime utc) => Local(utc).Date == Local(utcNow).Date ? Time(utc) : Stamp(utc);

        if (snap.Scanning)
        {
            var p = snap.ScanProgress;
            return string.Format(culture, "Scan running since {0}: {1:N0} folders, {2:N0} .apj so far. The list fills in as it goes.",
                TimeOrStamp(snap.ScanStartedUtc ?? utcNow), p?.DirectoriesSeen ?? 0, p?.ApjFound ?? 0);
        }

        if (snap.LastScanFinishedUtc is not { } last)
            return snap.UpdateHold ? "No scan yet. No scan until the update is applied." : "No scan yet; the first one is starting.";

        var from = snap.LastScanCompleted == false
            ? $"The last scan, {Stamp(last)}, ended early (see the Log tab), so this may be out of date."
            : $"From the scan that finished {Stamp(last)}.";

        string next;
        if (snap.UpdateHold) next = "No scan until the update is applied.";
        else if (snap.NextScanUtc is { } due && due > utcNow) next = $"Next scan at {TimeOrStamp(due)}.";
        else next = "Next scan starting now.";
        return from + " " + next;
    }
}
