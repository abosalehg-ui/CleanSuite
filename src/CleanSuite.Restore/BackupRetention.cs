using System.Globalization;
using System.Text.RegularExpressions;
using CleanSuite.Safety;

namespace CleanSuite.Restore;

/// <summary>
/// Deletes CleanSuite's own old backups and journals for good. Only when the user turned it on (Restore page): backups of erased
/// history still contain what was erased. Only names CleanSuite writes, directly in its own two folders, count; links and anything
/// else there stay. A backup is old when both the time in its name and its last change are.
/// </summary>
public static class BackupRetention
{
    public const int DefaultDays = 30;

    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private const string Stamp = @"\d{4}_\d{2}_\d{2}_\d{2}_\d{2}_\d{2}_(AM|PM)";
    private static readonly Regex BackupFile = new($@"^((Jnk|Dup) {Stamp}(\(\d+\))?\.zip|Reg {Stamp}(\(\d+\))?\.reg)$", Options);
    private static readonly Regex BackupFolder = new($"^(Startup|Shortcuts) {Stamp}$", Options);
    private static readonly Regex JournalFolder = new(@"^(\d{8}_\d{6}_\d{3})_[a-z-]+(_\d+)?$", Options);

    /// <returns>How many backups and journals were deleted. What cannot be deleted stays for the next time.</returns>
    public static (int Backups, int Journals) DeleteOld(int days = DefaultDays, string? backups = null, string? journals = null, DateTime? now = null)
    {
        var limit = (now ?? DateTime.Now).AddDays(-Math.Max(days, 1));
        bool Old(FileSystemInfo i, DateTime? named) =>
            named < limit && i.LastWriteTime < limit && (i.Attributes & FileAttributes.ReparsePoint) == 0;
        int b = 0, j = 0;
        foreach (var i in Items(backups ?? CleanSuitePaths.Backups))
            if ((i is FileInfo ? BackupFile : BackupFolder).IsMatch(i.Name) && Old(i, BackupCatalog.CreatedFrom(i.Name)) && Delete(i)) b++;
        foreach (var i in Items(journals ?? CleanSuitePaths.Journal))
            if (i is DirectoryInfo && JournalFolder.Match(i.Name) is { Success: true } m && Old(i, JournalTime(m.Groups[1].Value)) && Delete(i)) j++;
        return (b, j);
    }

    private static List<FileSystemInfo> Items(string folder)
    {
        try
        {
            var d = new DirectoryInfo(folder);
            return d.Exists && (d.Attributes & FileAttributes.ReparsePoint) == 0 ? d.EnumerateFileSystemInfos().ToList() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static DateTime? JournalTime(string stamp) =>
        DateTime.TryParseExact(stamp, "yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    /// <summary>These folders are flat: the files go first, and a folder that holds anything else (a subfolder, a link) stays.</summary>
    private static bool Delete(FileSystemInfo i)
    {
        try
        {
            if (i is DirectoryInfo d)
            {
                if (d.EnumerateFileSystemInfos().Any(x => x is DirectoryInfo || (x.Attributes & FileAttributes.ReparsePoint) != 0)) return false;
                foreach (var f in d.EnumerateFiles()) { f.Attributes = FileAttributes.Normal; f.Delete(); }
            }
            i.Delete();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
