using AvawareExportBot.Core;
using Xunit;

namespace AvawareExportBot.Core.Tests;

public sealed class MdbPlacementTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly DateTime _apjTime = new(2026, 11, 30, 18, 26, 31, 337, DateTimeKind.Utc);
    private readonly string _local;
    private readonly string _target;

    public MdbPlacementTests()
    {
        _local = _dir.File("work/export.mdb", bytes: 50);
        _dir.File("p/x.apj", _apjTime);
        _target = _dir.Combine("p", "x.mdb");
    }

    private string OldMdb(TimeSpan age) => _dir.File("p/x.mdb", _apjTime - age, bytes: 7);

    private bool PartialLeft => File.Exists(MdbPlacement.PartialPath(_target));

    [Fact]
    public void No_mdb_is_written_and_stamped_with_the_apj_time()
    {
        Assert.Null(MdbPlacement.BeforeExport(_target, _apjTime));
        Assert.Equal(PlaceResult.Written, MdbPlacement.Place(_local, _target, _apjTime));
        Assert.Equal(50, new FileInfo(_target).Length);
        Assert.Equal(_apjTime, File.GetLastWriteTimeUtc(_target));
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Out_of_date_mdb_is_replaced_and_stamped()
    {
        OldMdb(TimeSpan.FromHours(3));
        Assert.Null(MdbPlacement.BeforeExport(_target, _apjTime));
        Assert.Equal(PlaceResult.Replaced, MdbPlacement.Place(_local, _target, _apjTime));
        Assert.Equal(50, new FileInfo(_target).Length);
        Assert.Equal(_apjTime, File.GetLastWriteTimeUtc(_target));
        Assert.False(PartialLeft);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public void Current_mdb_is_kept(int secondsNewer)
    {
        OldMdb(TimeSpan.FromSeconds(-secondsNewer));
        Assert.Equal(PlaceResult.KeptCurrent, MdbPlacement.BeforeExport(_target, _apjTime));
        Assert.Equal(PlaceResult.KeptCurrent, MdbPlacement.Place(_local, _target, _apjTime));
        Assert.Equal(7, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Mdb_made_current_while_the_copy_ran_is_kept()
    {
        OldMdb(TimeSpan.FromHours(1));
        var files = new FakeFiles { AfterCopy = () => File.SetLastWriteTimeUtc(_target, _apjTime.AddMinutes(1)) };
        Assert.Equal(PlaceResult.KeptCurrent, MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.Equal(7, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Mdb_appearing_just_before_the_rename_is_kept()
    {
        var files = new FakeFiles { BeforeMove = () => _dir.File("p/x.mdb", _apjTime.AddMinutes(1), bytes: 9) };
        Assert.Equal(PlaceResult.KeptCurrent, MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.Equal(9, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Replace_refused_as_a_sharing_violation_keeps_the_old_mdb()
    {
        OldMdb(TimeSpan.FromHours(1));
        var files = new FakeFiles { MoveFails = new IOException("in use") { HResult = unchecked((int)0x80070020) } };
        Assert.Equal(PlaceResult.InUse, MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.Equal(7, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Replace_refused_as_access_denied_is_in_use_only_while_the_mdb_is_locked()
    {
        OldMdb(TimeSpan.FromHours(1));
        var locked = new FakeFiles { MoveFails = new UnauthorizedAccessException("denied") };
        locked.BeforeMove = () => locked.Locked = true;
        Assert.Equal(PlaceResult.InUse, MdbPlacement.Place(_local, _target, _apjTime, locked));

        var notLocked = new FakeFiles { MoveFails = new UnauthorizedAccessException("denied") };
        Assert.Throws<UnauthorizedAccessException>(() => MdbPlacement.Place(_local, _target, _apjTime, notLocked));
        Assert.Equal(7, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Mdb_held_open_is_left_alone_before_any_export()
    {
        OldMdb(TimeSpan.FromHours(1));
        var files = new FakeFiles { Locked = true };
        Assert.Equal(PlaceResult.Open, MdbPlacement.BeforeExport(_target, _apjTime, files));
        Assert.Equal(PlaceResult.Open, MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.Equal(7, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Mdb_held_open_by_a_real_handle_is_open()
    {
        if (!OperatingSystem.IsWindows()) return; // Share modes are a Windows feature; Linux locks are advisory.
        OldMdb(TimeSpan.FromHours(1));
        using (new FileStream(_target, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.Equal(PlaceResult.Open, MdbPlacement.BeforeExport(_target, _apjTime));
        Assert.Null(MdbPlacement.BeforeExport(_target, _apjTime));
    }

    [Fact]
    public void Leftover_ldb_beside_an_unlocked_mdb_does_not_hold_it_back()
    {
        OldMdb(TimeSpan.FromHours(1));
        _dir.File("p/x.ldb");
        Assert.Null(MdbPlacement.BeforeExport(_target, _apjTime));
        Assert.Equal(PlaceResult.Replaced, MdbPlacement.Place(_local, _target, _apjTime));
    }

    [Fact]
    public void Sharing_violation_on_the_partial_fails_the_attempt()
    {
        OldMdb(TimeSpan.FromHours(1));
        var files = new FakeFiles { CopyFails = new IOException("partial in use") { HResult = unchecked((int)0x80070020) } };
        Assert.Throws<IOException>(() => MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.Equal(7, new FileInfo(_target).Length);
    }

    [Fact]
    public void Older_mdb_appearing_just_before_the_rename_fails_the_attempt()
    {
        var files = new FakeFiles { BeforeMove = () => _dir.File("p/x.mdb", _apjTime.AddHours(-1), bytes: 9) };
        Assert.Throws<IOException>(() => MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.Equal(9, new FileInfo(_target).Length);
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Mdb_deleted_while_it_is_checked_counts_as_none()
    {
        OldMdb(TimeSpan.FromHours(1));
        var files = new FakeFiles { AfterGetTime = () => File.Delete(_target) };
        Assert.Null(MdbPlacement.BeforeExport(_target, _apjTime, files));
    }

    [Fact]
    public void Read_only_mdb_is_left_alone()
    {
        OldMdb(TimeSpan.FromHours(1));
        File.SetAttributes(_target, FileAttributes.ReadOnly);
        try
        {
            Assert.Equal(PlaceResult.ReadOnly, MdbPlacement.BeforeExport(_target, _apjTime));
            Assert.Equal(PlaceResult.ReadOnly, MdbPlacement.Place(_local, _target, _apjTime));
            Assert.Equal(7, new FileInfo(_target).Length);
            Assert.False(PartialLeft);
        }
        finally
        {
            File.SetAttributes(_target, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Unreachable_folder_is_folder_gone()
    {
        var target = _dir.Combine("gone", "x.mdb");
        Assert.Equal(PlaceResult.FolderGone, MdbPlacement.Place(_local, target, _apjTime));
    }

    [Fact]
    public void Other_io_errors_are_thrown_and_the_partial_removed()
    {
        var files = new FakeFiles { MoveFails = new IOException("disk full") };
        Assert.Throws<IOException>(() => MdbPlacement.Place(_local, _target, _apjTime, files));
        Assert.False(File.Exists(_target));
        Assert.False(PartialLeft);
    }

    [Fact]
    public void Lock_probe_sees_a_file_held_open()
    {
        if (!OperatingSystem.IsWindows()) return; // Share modes are a Windows feature; Linux locks are advisory.
        OldMdb(TimeSpan.Zero);
        Assert.False(SystemMdbFiles.Instance.IsLocked(_target));
        using (new FileStream(_target, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.True(SystemMdbFiles.Instance.IsLocked(_target));
        Assert.False(SystemMdbFiles.Instance.IsLocked(_target));
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>Real file operations, with hooks to make the races and refusals a share can produce.</summary>
    private sealed class FakeFiles : IMdbFiles
    {
        private readonly SystemMdbFiles _real = SystemMdbFiles.Instance;
        public Action? AfterCopy { get; init; }
        public Action? AfterGetTime { get; init; }
        public Action? BeforeMove { get; set; }
        public Exception? CopyFails { get; init; }
        public Exception? MoveFails { get; init; }
        public bool Locked { get; set; }

        public bool Exists(string path) => _real.Exists(path);
        public bool DirectoryExists(string path) => _real.DirectoryExists(path);
        public FileAttributes GetAttributes(string path) => _real.GetAttributes(path);
        public void SetLastWriteTimeUtc(string path, DateTime utc) => _real.SetLastWriteTimeUtc(path, utc);
        public void Delete(string path) => _real.Delete(path);
        public bool IsLocked(string path) => Locked;

        public DateTime GetLastWriteTimeUtc(string path)
        {
            var time = _real.GetLastWriteTimeUtc(path);
            AfterGetTime?.Invoke();
            return time;
        }

        public void Copy(string from, string to, bool overwrite)
        {
            if (CopyFails is not null) throw CopyFails;
            _real.Copy(from, to, overwrite);
            AfterCopy?.Invoke();
        }

        public void Move(string from, string to, bool overwrite)
        {
            BeforeMove?.Invoke();
            if (MoveFails is not null) throw MoveFails;
            _real.Move(from, to, overwrite);
        }
    }
}
