using System.Globalization;
using AvawareExportBot.Core;
using Xunit;

namespace AvawareExportBot.Core.Tests;

public sealed class QueueTextTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 17, 50, 0, DateTimeKind.Utc);

    private static ControllerSnapshot Snap(
        int pending = 0,
        bool scanning = false,
        ScanProgress? progress = null,
        DateTime? lastFinished = null,
        DateTime? next = null,
        bool updateHold = false,
        bool? lastCompleted = null,
        DateTime? scanStarted = null) =>
        new(RunState.Stopped, TimeSpan.Zero, TimeSpan.FromMinutes(60), Array.Empty<WorkerSnapshot>(),
            new StatusCounts(pending, 0, 0, 0), scanning, progress, lastFinished, next, updateHold, lastCompleted, scanStarted);

    private static string Describe(ControllerSnapshot snap, int shown = 0) =>
        QueueText.Describe(snap, shown, Now, TimeZoneInfo.Utc, CultureInfo.InvariantCulture);

    [Fact]
    public void Nothing_waiting_with_the_scan_it_is_from_and_the_next_one()
    {
        var text = Describe(Snap(lastFinished: Now.AddMinutes(-20), next: Now.AddMinutes(40), lastCompleted: true));
        Assert.Equal("Nothing waiting.  From the scan that finished 12/03/2026 17:30. Next scan at 18:30.", text);
    }

    [Fact]
    public void Pending_shows_how_many_of_how_many()
    {
        var text = Describe(Snap(pending: 1234, lastFinished: Now.AddMinutes(-20), next: Now.AddMinutes(40), lastCompleted: true), shown: 1000);
        Assert.StartsWith("Showing newest 1,000 of 1,234 pending.  From the scan that finished", text);
    }

    [Fact]
    public void A_running_scan_shows_when_it_started_and_how_far_it_got()
    {
        var text = Describe(Snap(pending: 3, scanning: true, progress: new ScanProgress(1520, 30211, 4),
            lastFinished: Now.AddDays(-2), next: Now.AddDays(-2).AddHours(1), lastCompleted: true, scanStarted: Now.AddMinutes(-12)), shown: 3);
        Assert.Equal("Showing newest 3 of 3 pending.  Scan running since 17:38: 1,520 folders, 30,211 .apj so far. The list fills in as it goes.", text);
    }

    [Fact]
    public void A_scan_that_has_not_reported_yet_shows_zero_so_far()
    {
        var text = Describe(Snap(scanning: true, scanStarted: Now));
        Assert.EndsWith("Scan running since 17:50: 0 folders, 0 .apj so far. The list fills in as it goes.", text);
    }

    [Fact]
    public void A_scan_that_started_on_another_day_shows_its_date()
    {
        var text = Describe(Snap(scanning: true, scanStarted: Now.AddHours(-18)));
        Assert.EndsWith("Scan running since 12/02/2026 23:50: 0 folders, 0 .apj so far. The list fills in as it goes.", text);
    }

    [Fact]
    public void A_list_loaded_after_the_count_never_contradicts_it()
    {
        // A running scan committed rows between the snapshot's count and the list query.
        var empty = Snap(scanning: true, scanStarted: Now);
        Assert.StartsWith("Showing newest 500 of 500 pending.", Describe(empty, shown: 500));
        var fewer = Snap(pending: 200, scanning: true, scanStarted: Now);
        Assert.StartsWith("Showing newest 700 of 700 pending.", Describe(fewer, shown: 700));
    }

    [Fact]
    public void A_due_scan_never_shows_a_time_that_has_passed()
    {
        var text = Describe(Snap(lastFinished: Now.AddDays(-2), next: Now.AddDays(-2).AddHours(1), lastCompleted: true));
        Assert.Equal("Nothing waiting.  From the scan that finished 12/01/2026 17:50. Next scan starting now.", text);
    }

    [Fact]
    public void A_next_scan_on_another_day_shows_its_date()
    {
        var text = Describe(Snap(lastFinished: Now, next: Now.AddHours(10), lastCompleted: true));
        Assert.EndsWith("Next scan at 12/04/2026 03:50.", text);
    }

    [Fact]
    public void A_scan_that_ended_early_says_the_list_may_be_out_of_date()
    {
        var text = Describe(Snap(lastFinished: Now.AddMinutes(-5), next: Now.AddMinutes(55), lastCompleted: false));
        Assert.Equal("Nothing waiting.  The last scan, 12/03/2026 17:45, ended early (see the Log tab), so this may be out of date. Next scan at 18:45.", text);
    }

    [Fact]
    public void An_update_hold_says_no_scan_until_it_is_applied()
    {
        var text = Describe(Snap(lastFinished: Now.AddHours(-2), next: Now.AddHours(-1), lastCompleted: true, updateHold: true));
        Assert.EndsWith("From the scan that finished 12/03/2026 15:50. No scan until the update is applied.", text);
    }

    [Fact]
    public void No_scan_yet()
    {
        Assert.Equal("Nothing waiting.  No scan yet; the first one is starting.", Describe(Snap()));
        Assert.Equal("Nothing waiting.  No scan yet. No scan until the update is applied.", Describe(Snap(updateHold: true)));
    }

    [Fact]
    public void Times_are_shown_in_the_given_zone()
    {
        var toronto = TimeZoneInfo.CreateCustomTimeZone("test-5", TimeSpan.FromHours(-5), "test-5", "test-5");
        var text = QueueText.Describe(Snap(lastFinished: Now.AddMinutes(-20), next: Now.AddMinutes(40), lastCompleted: true), 0, Now,
            toronto, CultureInfo.InvariantCulture);
        Assert.Equal("Nothing waiting.  From the scan that finished 12/03/2026 12:30. Next scan at 13:30.", text);
    }
}
