namespace AvawareExportBot.Core;

/// <summary>What happened when an export's .mdb was put beside its .apj, or why it was not.</summary>
public enum PlaceResult
{
    /// <summary>No .mdb was there; the new one was written.</summary>
    Written,
    /// <summary>An out-of-date .mdb was there; the new one replaced it.</summary>
    Replaced,
    /// <summary>A current .mdb is there (made by someone since the scan): it is kept and nothing is written.</summary>
    KeptCurrent,
    /// <summary>The out-of-date .mdb is held open by another program: left as it is, to try again later.</summary>
    Open,
    /// <summary>The out-of-date .mdb is read-only: left as it is; the bot never clears the attribute.</summary>
    ReadOnly,
    /// <summary>The replace was refused because the .mdb is in use: the old one is kept, to try again later.</summary>
    InUse,
    /// <summary>The .apj's folder or share cannot be reached.</summary>
    FolderGone,
}

/// <summary>The file operations <see cref="MdbPlacement"/> uses; real <see cref="System.IO"/> by default, faked in tests.</summary>
public interface IMdbFiles
{
    bool Exists(string path);
    bool DirectoryExists(string path);
    FileAttributes GetAttributes(string path);
    DateTime GetLastWriteTimeUtc(string path);
    void SetLastWriteTimeUtc(string path, DateTime utc);
    void Copy(string from, string to, bool overwrite);
    void Move(string from, string to, bool overwrite);
    void Delete(string path);

    /// <summary>True when another process holds the file open so that it cannot be opened exclusively.</summary>
    bool IsLocked(string path);
}

public sealed class SystemMdbFiles : IMdbFiles
{
    public static SystemMdbFiles Instance { get; } = new();

    public bool Exists(string path) => File.Exists(path);
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
    public DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(path);
    public void SetLastWriteTimeUtc(string path, DateTime utc) => File.SetLastWriteTimeUtc(path, utc);
    public void Copy(string from, string to, bool overwrite) => File.Copy(from, to, overwrite);
    public void Move(string from, string to, bool overwrite) => File.Move(from, to, overwrite);
    public void Delete(string path) => File.Delete(path);

    public bool IsLocked(string path)
    {
        try
        {
            // The probe asks for read access only and closes at once, so it never changes the file.
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException ex) when (MdbPlacement.IsSharingViolation(ex))
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Puts an export's .mdb beside its .apj (ruling in #39). A .mdb older than the .apj it was made from is out of date and
/// is replaced; a current one is kept. Every .mdb written carries the last write time the .apj had when the export
/// copied it, so the scan's out-of-date check is exact and this PC's clock never matters. The new .mdb goes in with one
/// rename, so the share never holds a half-written one and the old one stays until the new one is complete.
/// Only the .apj's own &lt;base&gt;.mdb is ever replaced; a .apj is never touched.
/// </summary>
public static class MdbPlacement
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    public static string PartialPath(string target) => target + ".partial";

    internal static bool IsSharingViolation(IOException ex) => ex.HResult is SharingViolation or LockViolation;

    /// <summary>
    /// The check made before an export runs: null to go on and export, or why not (<see cref="PlaceResult.KeptCurrent"/>,
    /// <see cref="PlaceResult.Open"/>, <see cref="PlaceResult.ReadOnly"/>). An open .mdb is found here, so it costs no export.
    /// Open means held open by another program, found with <see cref="IMdbFiles.IsLocked"/>. A .ldb beside the .mdb is not
    /// taken as a sign, because Access leaves one behind after a crash and it would hold the .mdb back for good.
    /// </summary>
    public static PlaceResult? BeforeExport(string target, DateTime apjTimeUtc, IMdbFiles? files = null) =>
        Check(target, apjTimeUtc, files ?? SystemMdbFiles.Instance);

    /// <summary>
    /// Copies <paramref name="localMdb"/> to &lt;target&gt;.partial, stamps it with <paramref name="apjTimeUtc"/> and renames it
    /// onto <paramref name="target"/>, replacing a target only when it is out of date. The .partial is always removed.
    /// IO errors other than the ones named by <see cref="PlaceResult"/> are thrown.
    /// The target is checked again just before the rename, but a current .mdb written in the moment between that check
    /// and the rename is still replaced. The window is one call long and is left open on purpose: closing it would need
    /// a replace with a backup to restore, for a race that needs a hand export to land within that moment.
    /// </summary>
    public static PlaceResult Place(string localMdb, string target, DateTime apjTimeUtc, IMdbFiles? files = null)
    {
        var f = files ?? SystemMdbFiles.Instance;
        var partial = PartialPath(target);
        var folder = Path.GetDirectoryName(target) ?? "";
        var renaming = false;
        var replacing = false;
        try
        {
            if (Check(target, apjTimeUtc, f) is { } before) return before;
            f.Copy(localMdb, partial, overwrite: true);
            f.SetLastWriteTimeUtc(partial, apjTimeUtc);
            // Checked again: someone may have made or opened the .mdb while the copy ran.
            if (Check(target, apjTimeUtc, f) is { } after) return after;
            replacing = f.Exists(target);
            renaming = true;
            f.Move(partial, target, overwrite: replacing);
            return replacing ? PlaceResult.Replaced : PlaceResult.Written;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Someone else's .mdb appeared between the check and the rename. It is kept when it is current; an older one
            // fails this attempt, and the next pass replaces it.
            if (renaming && !replacing && ex is IOException && Try(() => f.Exists(target) && f.GetLastWriteTimeUtc(target) >= apjTimeUtc))
                return PlaceResult.KeptCurrent;
            // An open .mdb refuses the replace either as a sharing violation or as access denied, and the probe tells the
            // second apart from a real permission problem. A sharing violation on the .partial before the rename is not
            // about the .mdb, so it falls through and fails the attempt.
            if (renaming && replacing && (ex is IOException io && IsSharingViolation(io) || Try(() => f.IsLocked(target))))
                return PlaceResult.InUse;
            if (!Try(() => f.DirectoryExists(folder))) return PlaceResult.FolderGone;
            throw;
        }
        finally
        {
            Try(() =>
            {
                if (f.Exists(partial)) f.Delete(partial);
                return true;
            });
        }
    }

    private static PlaceResult? Check(string target, DateTime apjTimeUtc, IMdbFiles f)
    {
        try
        {
            if (!f.Exists(target)) return null;
            if (f.GetLastWriteTimeUtc(target) >= apjTimeUtc) return PlaceResult.KeptCurrent;
            if (f.IsLocked(target)) return PlaceResult.Open;
            if ((f.GetAttributes(target) & FileAttributes.ReadOnly) != 0) return PlaceResult.ReadOnly;
            return null;
        }
        catch (FileNotFoundException)
        {
            // The .mdb was deleted while it was being checked, so there is no target and the export goes on.
            return null;
        }
    }

    /// <summary>Runs a check whose own IO error must not hide the one being handled; false when it throws.</summary>
    private static bool Try(Func<bool> check)
    {
        try { return check(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
