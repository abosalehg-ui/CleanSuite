using System.Text.Json;

namespace CleanSuite.Safety;

/// <summary>
/// The backups that are folders with plain copies: "Startup &lt;time&gt;" (files taken out of a Startup folder) and "Shortcuts
/// &lt;time&gt;" (shortcuts before they were pointed at another file). Where each copy came from is kept in
/// "cleansuite-origin.json" inside the folder, and both are recorded in the ledger of the backup folder; for the folders of
/// version 1.1 and earlier, which have no such file, the journal still knows it.
/// </summary>
public static class FolderBackup
{
    public const string ManifestName = "cleansuite-origin.json";
    public const string StartupPrefix = "Startup ", ShortcutsPrefix = "Shortcuts ";

    public sealed record Entry(string Name, string OriginalPath);

    /// <param name="OriginalPath">Validated path the copy came from; null when it is not known.</param>
    /// <param name="Trusted">CleanSuite wrote the copy and its origin, and both are unchanged.</param>
    public sealed record Copy(string Path, string? OriginalPath, bool Trusted);

    private static string Ledger(string folder) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(folder))!, BackupLedger.FileName);

    /// <summary>Notes where a copy came from. False when that could not be written (the journal then remains the only record).</summary>
    public static bool Remember(string copy, string originalPath)
    {
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(copy))!;
        var file = System.IO.Path.Combine(folder, ManifestName);
        try
        {
            // Two copies made within the same second share a folder.
            var name = System.IO.Path.GetFileName(copy);
            var entries = Manifest(folder).Where(e => !e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Append(new Entry(name, originalPath)).ToList();
            File.WriteAllText(file, JsonSerializer.Serialize(entries));
            return BackupLedger.Record(copy, Ledger(folder)) && BackupLedger.Record(file, Ledger(folder));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The copies in a backup folder (the origin file itself is not one).</summary>
    public static IReadOnlyList<FileInfo> Files(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles().Where(f => !f.Name.Equals(ManifestName, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Every copy with the place it came from.</summary>
    /// <param name="journalBase">Where the journals are (for folders without an origin file).</param>
    public static IReadOnlyList<Copy> Read(string folder, string? journalBase = null)
    {
        var manifest = Manifest(folder);
        bool trusted = BackupLedger.Status(System.IO.Path.Combine(folder, ManifestName), Ledger(folder)) == BackupTrust.Verified;
        Dictionary<string, string>? journal = null;
        return Files(folder).Select(f =>
        {
            var from = manifest.FirstOrDefault(e => e.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase))?.OriginalPath;
            bool known = from != null;
            from ??= (journal ??= FromJournal(folder, journalBase ?? OperationJournal.DefaultBaseFolder)).GetValueOrDefault(f.FullName);
            return new Copy(f.FullName, JunkBackupArchive.ValidateOriginalPath(from, out _),
                known && trusted && BackupLedger.Status(f.FullName, Ledger(folder)) == BackupTrust.Verified);
        }).ToList();
    }

    private static List<Entry> Manifest(string folder)
    {
        var file = System.IO.Path.Combine(folder, ManifestName);
        try
        {
            return File.Exists(file)
                ? (JsonSerializer.Deserialize<List<Entry?>>(File.ReadAllText(file)) ?? []).OfType<Entry>().Where(e => e.Name != null && e.OriginalPath != null).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Copy → original, from the "move" (startup) and "retarget" (shortcuts) lines of the journals.</summary>
    private static Dictionary<string, string> FromJournal(string folder, string journalBase)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(journalBase)) return map;
        var inside = System.IO.Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        try
        {
            foreach (var file in new[] { "*_startup*", "*_shortcuts*" }.SelectMany(p => Directory.EnumerateDirectories(journalBase, p))
                         .Select(d => System.IO.Path.Combine(d, "journal.jsonl")).Where(File.Exists))
            {
                IReadOnlyList<JournalEntry> lines;
                try { lines = OperationJournal.Read(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { continue; }
                foreach (var l in lines)
                {
                    if (l.BackupRef == null || !l.BackupRef.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) continue;
                    if (l.Action == "move") map[l.BackupRef] = l.Target;
                    else if (l.Action == "retarget" && l.Target.IndexOf(" -> ", StringComparison.Ordinal) is > 0 and var i) map[l.BackupRef] = l.Target[..i];
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return map;
    }

    /// <summary>
    /// Puts the copies back where they came from; the copies stay. A startup file is not written over one that is there now. A
    /// shortcut is, because pointing it elsewhere left it in place: the current one is copied to a new "Shortcuts" backup first.
    /// A copy that cannot be verified goes neither into the Startup folder of all users nor into the program folders.
    /// </summary>
    /// <param name="userStartup">Tests replace the user's Startup folder.</param>
    public static JunkBackupArchive.RestoreReport Restore(string folder, bool replaceExisting, ProtectedPaths? protectedPaths = null,
        string? journalBase = null, string? userStartup = null)
    {
        var prot = protectedPaths ?? ProtectedPaths.ForCurrentSystem();
        userStartup ??= Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var copies = Read(folder, journalBase);
        var skipped = new List<(string, string)>();
        int restored = 0;
        using var journal = new OperationJournal("restore", journalBase);
        foreach (var c in copies)
        {
            var why = c.OriginalPath == null ? "original location unknown" : Refused(c.OriginalPath, c.Trusted, prot, userStartup);
            var dest = c.OriginalPath ?? c.Path;
            if (why == null && new FileInfo(dest).LinkTarget != null) why = "reparse point";
            if (why == null && File.Exists(dest) && !replaceExisting) why = "exists";
            if (why == null)
                try
                {
                    if (File.Exists(dest))
                    {
                        var kept = CopyOf(dest, System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(folder))!, ShortcutsPrefix);
                        journal.Record("copy", dest, true, backupRef: kept);
                    }
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                    File.Copy(c.Path, dest, overwrite: replaceExisting);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    why = e is UnauthorizedAccessException ? "requires administrator rights" : e.Message;
                }
            journal.Record("restore", dest, why == null, backupRef: c.Path, error: why);
            if (why == null) restored++; else skipped.Add((dest, why));
        }
        return new JunkBackupArchive.RestoreReport(restored, skipped, journal.FilePath);
    }

    /// <summary>Copies a file into a new "&lt;prefix&gt;&lt;time&gt;" folder and notes where it came from; returns the copy.</summary>
    public static string CopyOf(string file, string backupFolder, string prefix)
    {
        var folder = System.IO.Path.Combine(backupFolder, prefix + BackupNames.Timestamp());
        Directory.CreateDirectory(folder);
        var copy = FreeName(folder, System.IO.Path.GetFileName(file));
        File.Copy(file, copy);
        Remember(copy, file);
        return copy;
    }

    /// <summary>A path in the folder that is not taken yet ("name.lnk", "name(1).lnk", …).</summary>
    public static string FreeName(string folder, string name)
    {
        var path = System.IO.Path.Combine(folder, name);
        for (int n = 1; File.Exists(path); n++)
            path = System.IO.Path.Combine(folder, System.IO.Path.GetFileNameWithoutExtension(name) + $"({n})" + System.IO.Path.GetExtension(name));
        return path;
    }

    private static string? Refused(string dest, bool trusted, ProtectedPaths prot, string userStartup)
    {
        string? Check(string path)
        {
            if (prot.Check(path) is { } why && why.StartsWith("protected system", StringComparison.Ordinal)) return why;
            why = JunkBackupArchive.RefusedDestination(path, trusted);
            bool own = userStartup.Length > 0 && path.StartsWith(userStartup.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            return why == "startup folder" && (trusted || own) ? null : why;
        }
        if (Check(dest) is { } refused) return refused;
        var real = ProtectedPaths.RealDestination(dest);
        return real != null && !real.Equals(dest, StringComparison.OrdinalIgnoreCase) && Check(real) != null
            ? "protected location reached through a link or short name: " + real : null;
    }
}
