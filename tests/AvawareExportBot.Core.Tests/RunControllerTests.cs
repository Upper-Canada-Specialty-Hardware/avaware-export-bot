using AvawareExportBot.Core;
using Xunit;

namespace AvawareExportBot.Core.Tests;

public sealed class RunControllerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly StateStore _store;
    private readonly FakeClock _clock = new();
    private readonly FakeIdle _idle = new();
    private readonly FakeRunner _runner = new();
    private readonly FakeScanner _scanner;
    private readonly ListLog _log = new();
    private readonly Settings _settings = new() { Workers = 2, IdleMinutes = 60, RescanMinutes = 60, MaxAttempts = 3 };
    private readonly RunController _c;

    public RunControllerTests()
    {
        _store = new StateStore(_dir.Combine("state.db"));
        _scanner = new FakeScanner(_store, _clock);
        _c = new RunController(_store, _runner, _scanner, _idle, _clock, _log, () => _settings);
    }

    private void Files(int n)
    {
        _scanner.NextResult = Enumerable.Range(0, n)
            .Select(i => new ScannedApj($@"T:\p{i}.apj", 100, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i), false))
            .ToList();
    }

    /// <summary>Advances past the idle poll interval and ticks.</summary>
    private void Step(TimeSpan? by = null)
    {
        _clock.Advance(by ?? RunController.IdlePoll);
        _c.Tick();
    }

    [Fact]
    public void Starts_armed_and_scans_but_exports_nothing_until_started_or_idle()
    {
        Files(3);
        Step();
        Assert.Equal(RunState.Armed, _c.State);
        Assert.Equal(1, _scanner.Runs);
        Assert.Equal(3, _store.GetCounts().Pending);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void Start_scans_then_fills_at_most_the_configured_workers()
    {
        Files(5);
        _c.Start();
        Step();
        Assert.Equal(RunState.Running, _c.State);
        Assert.Equal(1, _scanner.Runs);
        Assert.Equal(2, _runner.Calls.Count);
        Step();
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Equal(2, _runner.MaxConcurrent);
    }

    [Fact]
    public void Exports_newest_first()
    {
        Files(3);
        _c.Start();
        Step();
        Assert.Equal(@"T:\p2.apj", _runner.Calls[0].Path);
        Assert.Equal(@"T:\p1.apj", _runner.Calls[1].Path);
    }

    [Fact]
    public void A_finished_export_frees_its_slot_for_the_next()
    {
        Files(3);
        _c.Start();
        Step();
        _runner.Finish(0, ExportOutcome.Ok(TimeSpan.FromSeconds(5)));
        Assert.Equal(FileStatus.Done, _store.Get(@"T:\p2.apj")!.Status);
        Step();
        Assert.Equal(3, _runner.Calls.Count);
        Assert.Equal(0, _runner.Calls[2].Worker);
    }

    [Fact]
    public void Input_is_ignored_while_running_from_start()
    {
        Files(1);
        _c.Start();
        Step();
        _idle.Input();
        Step();
        Assert.Equal(RunState.Running, _c.State);
    }

    [Fact]
    public void Idle_threshold_auto_runs_and_input_returns_to_armed_without_cancelling()
    {
        Files(5);
        _idle.IdleTime = TimeSpan.FromMinutes(59);
        Step();
        Assert.Equal(RunState.Armed, _c.State);

        _idle.IdleTime = TimeSpan.FromMinutes(60);
        Step();
        Assert.Equal(RunState.IdleRunning, _c.State);
        Assert.Equal(2, _runner.Calls.Count);

        _idle.Input();
        Step();
        Assert.Equal(RunState.Armed, _c.State);
        Assert.All(_runner.Calls, c => Assert.False(c.Ct.IsCancellationRequested));
        Assert.Equal(2, _runner.Running);

        _runner.Finish(0, ExportOutcome.Ok(TimeSpan.FromMinutes(1)));
        Step();
        Assert.Equal(2, _runner.Calls.Count); // no new claims in Armed
        Assert.Equal(1, _store.GetCounts().Done);
    }

    [Fact]
    public void Stopped_never_idle_runs()
    {
        Files(1);
        _c.Stop();
        _idle.IdleTime = TimeSpan.FromHours(5);
        Step();
        Assert.Equal(RunState.Stopped, _c.State);
        Assert.Empty(_runner.Calls);
    }

    [Theory]
    [InlineData("pause", RunState.Armed)]
    [InlineData("stop", RunState.Stopped)]
    public void Pause_and_stop_let_running_exports_finish(string button, RunState expected)
    {
        Files(4);
        _c.Start();
        Step();
        if (button == "pause") _c.Pause(); else _c.Stop();
        Step();
        Assert.Equal(expected, _c.State);
        Assert.All(_runner.Calls, c => Assert.False(c.Ct.IsCancellationRequested));
        _runner.Finish(0, ExportOutcome.Ok(TimeSpan.Zero));
        _runner.Finish(1, ExportOutcome.Ok(TimeSpan.Zero));
        Step();
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Equal(2, _store.GetCounts().Done);
    }

    [Fact]
    public void Pause_keeps_idle_auto_run_armed()
    {
        Files(1);
        _c.Start();
        _c.Pause();
        _idle.IdleTime = TimeSpan.FromMinutes(61);
        Step();
        Assert.Equal(RunState.IdleRunning, _c.State);
    }

    [Fact]
    public void Failures_retry_then_give_up_and_cancel_counts_nothing()
    {
        Files(1);
        _settings.Workers = 1;
        _c.Start();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Step(attempt == 1 ? null : TimeSpan.FromMinutes(_settings.RescanMinutes));
            Assert.Equal(attempt, _runner.Calls.Count);
            _runner.Finish(attempt - 1, ExportOutcome.Fail("boom", TimeSpan.Zero));
            Step();
            Assert.Equal(attempt, _runner.Calls.Count); // not retried back to back
        }
        var row = _store.Get(@"T:\p0.apj")!;
        Assert.Equal(FileStatus.Failed, row.Status);
        Assert.Equal(3, row.Attempts);
        Step();
        Assert.Equal(3, _runner.Calls.Count);

        _store.Retry(@"T:\p0.apj");
        Step();
        Assert.Equal(4, _runner.Calls.Count);
        _runner.Finish(3, ExportOutcome.Cancel(TimeSpan.Zero));
        row = _store.Get(@"T:\p0.apj")!;
        Assert.Equal(FileStatus.Pending, row.Status);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public void Engine_exception_counts_as_a_failure()
    {
        Files(1);
        _settings.Workers = 1;
        _c.Start();
        Step();
        _runner.Calls[0].Done.SetException(new InvalidOperationException("kaboom"));
        var row = _store.Get(@"T:\p0.apj")!;
        Assert.Equal(1, row.Attempts);
        Assert.Contains("kaboom", row.LastError);
    }

    [Fact]
    public void Scans_run_hourly_in_every_state()
    {
        Files(0);
        Step(); // The app is armed at launch and has no scan yet.
        Assert.Equal(1, _scanner.Runs);
        Step(TimeSpan.FromMinutes(59));
        Assert.Equal(1, _scanner.Runs);
        Step(TimeSpan.FromMinutes(1));
        Assert.Equal(2, _scanner.Runs);

        _c.Stop();
        Step(TimeSpan.FromMinutes(60));
        Assert.Equal(3, _scanner.Runs);

        _c.Start();
        Step(); // Starting does not scan again while the last scan is under an hour old.
        Assert.Equal(3, _scanner.Runs);
        Step(TimeSpan.FromMinutes(60));
        Assert.Equal(4, _scanner.Runs);

        _c.Pause();
        Step(TimeSpan.FromMinutes(60));
        Assert.Equal(5, _scanner.Runs);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pause")]
    public void Stopped_and_paused_scan_when_due_and_start_no_export(string button)
    {
        Files(3);
        if (button == "stop") _c.Stop(); else _c.Pause();
        Step();
        Assert.Equal(1, _scanner.Runs);
        Assert.Equal(3, _store.GetCounts().Pending);
        Step(TimeSpan.FromMinutes(60));
        Assert.Equal(2, _scanner.Runs);
        Assert.Empty(_runner.Calls);
    }

    [Theory]
    [InlineData(RunState.Armed)]
    [InlineData(RunState.Stopped)]
    public void A_relaunch_with_a_stale_last_scan_scans_at_once_without_exporting(RunState given)
    {
        Files(1);
        Step();
        Assert.Equal(1, _scanner.Runs);

        _clock.Advance(TimeSpan.FromMinutes(61));
        var relaunched = new RunController(_store, _runner, _scanner, _idle, _clock, _log, () => _settings, given);
        relaunched.Tick();
        Assert.Equal(2, _scanner.Runs);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void A_relaunch_with_a_fresh_last_scan_waits_for_the_interval()
    {
        Files(1);
        Step();
        _clock.Advance(TimeSpan.FromMinutes(30));
        var relaunched = new RunController(_store, _runner, _scanner, _idle, _clock, _log, () => _settings, RunState.Stopped);
        relaunched.Tick();
        Assert.Equal(1, _scanner.Runs);
        Assert.True(relaunched.Snapshot().LastScanCompleted);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pause")]
    [InlineData("start")]
    public void Scan_now_scans_at_once_in_any_state_and_the_schedule_counts_from_it(string button)
    {
        Files(1);
        Step();
        Assert.Equal(1, _scanner.Runs);
        if (button == "stop") _c.Stop(); else if (button == "pause") _c.Pause(); else _c.Start();
        Step(TimeSpan.FromMinutes(10));
        Assert.Equal(1, _scanner.Runs);

        Assert.True(_c.ScanNow());
        Assert.Equal(2, _scanner.Runs);
        Assert.Contains(_log.Lines, l => l == "INFO Scan now pressed: scan started.");
        Step(TimeSpan.FromMinutes(59));
        Assert.Equal(2, _scanner.Runs);
        Step(TimeSpan.FromMinutes(1));
        Assert.Equal(3, _scanner.Runs);
    }

    [Fact]
    public void Scan_now_is_refused_while_a_scan_runs()
    {
        Files(1);
        _scanner.Hang = true;
        Step();
        Assert.Equal(1, _scanner.Runs);
        var snap = _c.Snapshot();
        Assert.True(snap.Scanning);
        Assert.True(_c.ScanRunning);
        Assert.Equal(_clock.UtcNow, snap.ScanStartedUtc);

        Assert.False(_c.ScanNow());
        Assert.Equal(1, _scanner.Runs);
        Assert.Contains(_log.Lines, l => l == "INFO Scan now pressed: not started (a scan is already running).");

        _scanner.Hang = false;
        _scanner.Release();
        snap = _c.Snapshot();
        Assert.False(snap.Scanning);
        Assert.False(_c.ScanRunning);
        Assert.Null(snap.ScanStartedUtc);
        Assert.True(_c.ScanNow());
        Assert.Equal(2, _scanner.Runs);
    }

    [Theory]
    [InlineData(2, true, "2 export(s) and the scan")]
    [InlineData(2, false, "2 export(s)")]
    [InlineData(0, true, "the scan")]
    [InlineData(0, false, null)]
    public void An_update_says_what_it_waits_for(int exports, bool scanning, string? expected)
    {
        Assert.Equal(expected, RunController.DrainWaitText(exports, scanning));
    }

    [Fact]
    public void Scan_now_is_refused_during_an_update_hold()
    {
        _c.UpdateHold = true;
        Assert.False(_c.ScanNow());
        Step();
        Assert.Equal(0, _scanner.Runs);
        Assert.Contains(_log.Lines, l => l.Contains("not started (an update is waiting to be applied)"));
    }

    [Fact]
    public async Task Scan_now_is_refused_once_the_app_is_exiting()
    {
        await _c.ShutdownAsync(TimeSpan.FromSeconds(1));
        Assert.False(_c.ScanNow());
        Assert.Equal(0, _scanner.Runs);
    }

    [Fact]
    public void Snapshot_says_whether_the_last_scan_saw_the_whole_root()
    {
        Files(1);
        Assert.Null(_c.Snapshot().LastScanCompleted);
        Step();
        Assert.True(_c.Snapshot().LastScanCompleted);

        _scanner.Fail = true;
        Step(TimeSpan.FromMinutes(60));
        Assert.False(_c.Snapshot().LastScanCompleted);

        _scanner.Fail = false;
        _scanner.Throw = true;
        Step(TimeSpan.FromMinutes(60));
        Assert.False(_c.Snapshot().LastScanCompleted);

        _scanner.Throw = false;
        Step(TimeSpan.FromMinutes(60));
        Assert.True(_c.Snapshot().LastScanCompleted);
    }

    [Fact]
    public void Failed_scan_waits_for_the_interval_and_keeps_rows()
    {
        Files(2);
        _c.Start();
        Step();
        Assert.Equal(2, _store.GetCounts().Total);
        _scanner.Fail = true;
        Step(TimeSpan.FromMinutes(60));
        Assert.Equal(2, _scanner.Runs);
        Step();
        Assert.Equal(2, _scanner.Runs);
        Assert.Equal(2, _store.GetCounts().Total); // an incomplete scan that saw nothing deletes nothing
    }

    [Fact]
    public void Scanner_exception_is_logged_and_waits_for_the_interval()
    {
        Files(1);
        _scanner.Throw = true;
        _c.Start();
        Step();
        Step();
        Assert.Equal(1, _scanner.Runs);
        Assert.Contains(_log.Lines, l => l.StartsWith("ERROR") && l.Contains("scanner crashed"));
    }

    [Fact]
    public void Deferred_counts_no_attempt_and_rests_the_slot()
    {
        Files(3);
        _settings.Workers = 1;
        _c.Start();
        Step();
        _runner.Finish(0, ExportOutcome.Defer("share unreachable", TimeSpan.Zero));
        var row = _store.Get(@"T:\p2.apj")!;
        Assert.Equal(FileStatus.Pending, row.Status);
        Assert.Equal(0, row.Attempts);

        Step();
        Assert.Single(_runner.Calls); // slot resting
        Step(RunController.SlotCooldown);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Equal(@"T:\p1.apj", _runner.Calls[1].Path); // p2 waits out its retry time
    }

    [Fact]
    public void Deferred_wait_on_one_file_leaves_the_slot_free()
    {
        Files(3);
        _settings.Workers = 1;
        _c.Start();
        Step();
        _runner.Finish(0, ExportOutcome.Defer("the .mdb is open in another program", TimeSpan.Zero, restSlot: false));
        Assert.Equal(0, _store.Get(@"T:\p2.apj")!.Attempts);

        Step();
        Assert.Equal(2, _runner.Calls.Count); // The slot does not rest, so the next file starts at once.
        Assert.Equal(@"T:\p1.apj", _runner.Calls[1].Path); // The deferred p2 waits out its retry time.
    }

    [Fact]
    public void First_scan_is_scheduled_from_the_last_completed_scan()
    {
        Files(1);
        _c.Start();
        Step();
        Assert.Equal(1, _scanner.Runs);
        // An incomplete scan recorded after it (e.g. cut short by exit) must not delay a relaunch's scan.
        var cut = _store.BeginScan(_clock.UtcNow.AddMinutes(30));
        _store.FinishScan(cut, _clock.UtcNow.AddMinutes(30), 0, 0, Array.Empty<string>(), completed: false);

        _clock.Advance(TimeSpan.FromMinutes(61));
        var relaunched = new RunController(_store, _runner, _scanner, _idle, _clock, _log, () => _settings);
        relaunched.Start();
        relaunched.Tick();
        Assert.Equal(2, _scanner.Runs);
    }

    [Fact]
    public async Task Shutdown_cancels_running_exports_back_to_pending()
    {
        Files(3);
        _c.Start();
        Step();
        await _c.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.All(_runner.Calls, c => Assert.True(c.Ct.IsCancellationRequested));
        Assert.Equal(0, _store.GetCounts().Exporting);
        Assert.Equal(3, _store.GetCounts().Pending);
        Assert.All(new[] { @"T:\p2.apj", @"T:\p1.apj" }, p => Assert.Equal(0, _store.Get(p)!.Attempts));
    }

    [Fact]
    public void Snapshot_shows_workers_and_counts()
    {
        Files(3);
        _c.Start();
        Step();
        var snap = _c.Snapshot();
        Assert.Equal(RunState.Running, snap.State);
        Assert.Equal(2, snap.Workers.Count);
        Assert.All(snap.Workers, w => Assert.NotNull(w.ApjPath));
        Assert.Equal(1, snap.Counts.Pending);
        Assert.Equal(2, snap.Counts.Exporting);
        Assert.NotNull(snap.LastScanFinishedUtc);
    }

    [Fact]
    public void Update_hold_starts_nothing_new_and_drains_the_running_exports()
    {
        Files(5);
        _c.Start();
        Step();
        Assert.Equal(2, _runner.Calls.Count);

        _c.UpdateHold = true;
        _runner.Finish(0, ExportOutcome.Ok(TimeSpan.FromSeconds(1)));
        Step();
        Assert.Equal(2, _runner.Calls.Count); // the free slot stays free
        Assert.False(_c.IsDrained);            // one export is still running, so the update must wait

        _runner.Finish(1, ExportOutcome.Ok(TimeSpan.FromSeconds(1)));
        Step();
        Assert.True(_c.IsDrained);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.True(_c.Snapshot().UpdateHold);

        Step(TimeSpan.FromMinutes(_settings.RescanMinutes + 1));
        Assert.Equal(1, _scanner.Runs); // no scan starts during the hold either
    }

    [Fact]
    public void Update_hold_leaves_the_users_state_alone_and_lifting_it_resumes()
    {
        Files(5);
        _c.UpdateHold = true;
        _c.Start();
        Step();
        Assert.Equal(RunState.Running, _c.State);
        Assert.Empty(_runner.Calls);
        _c.Pause();
        Assert.Equal(RunState.Armed, _c.State);
        _c.Stop();
        Assert.Equal(RunState.Stopped, _c.State);

        _c.Start();
        _c.UpdateHold = false;
        Step();
        Assert.Equal(2, _runner.Calls.Count);
    }

    [Fact]
    public void Drained_means_no_export_and_no_scan()
    {
        Assert.True(_c.IsDrained);
        Files(1);
        _c.Start();
        Step();
        Assert.False(_c.IsDrained);
        _runner.Finish(0, ExportOutcome.Ok(TimeSpan.FromSeconds(1)));
        Assert.True(_c.IsDrained);
    }

    [Theory]
    [InlineData(RunState.Running, RunState.Running)]
    [InlineData(RunState.Stopped, RunState.Stopped)]
    [InlineData(RunState.IdleRunning, RunState.Armed)]
    public void An_updated_app_starts_in_the_state_it_was_given(RunState given, RunState expected)
    {
        var c = new RunController(_store, _runner, _scanner, _idle, _clock, _log, () => _settings, given);
        Assert.Equal(expected, c.State);
    }

    [Fact]
    public void An_updated_app_started_running_exports_straight_away()
    {
        Files(3);
        var c = new RunController(_store, _runner, _scanner, _idle, _clock, _log, () => _settings, RunState.Running);
        _clock.Advance(RunController.IdlePoll);
        c.Tick();
        Assert.Equal(2, _runner.Calls.Count);
    }

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }
}
