using CleanSuite.App;
using CleanSuite.Restore;
using CleanSuite.Safety;

namespace CleanSuite.Tests;

/// <summary>Backups that are folders (startup files, shortcuts), old backups, and the saved settings. Temp sandboxes only.</summary>
public class FolderBackupTests
{
    private static string Text(Sandbox sb, string rel, string text)
    {
        var p = Path.Combine(sb.Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    [Fact]
    public void A_startup_file_goes_back_and_never_over_one_that_is_there()
    {
        using var sb = new Sandbox();
        var (bak, journals) = (Path.Combine(sb.Root, "bak"), Path.Combine(sb.Root, "_j"));
        var original = Text(sb, @"startup\a.cmd", "old");
        FolderBackup.CopyOf(original, bak, FolderBackup.StartupPrefix);
        File.Delete(original);

        var item = Assert.Single(BackupCatalog.List([bak]));
        Assert.Equal(BackupKind.StartupFiles, item.Kind);
        Assert.True(item.IsFolder && item.Exists);
        Assert.Equal(3, item.Size);                                                  // the origin file is not counted
        var copy = Assert.Single(BackupCatalog.FolderCopies(item, journals));
        Assert.Equal(original, copy.OriginalPath, ignoreCase: true);
        Assert.True(copy.Trusted);

        Assert.Equal(1, BackupCatalog.RestoreFolder(item, new ProtectedPaths(), journals).Restored);
        Assert.Equal("old", File.ReadAllText(original));
        File.WriteAllText(original, "newer");
        var again = BackupCatalog.RestoreFolder(item, new ProtectedPaths(), journals);
        Assert.Equal("exists", Assert.Single(again.Skipped).Reason);
        Assert.Equal("newer", File.ReadAllText(original));
    }

    [Fact]
    public void A_shortcut_is_replaced_after_the_current_one_was_copied()
    {
        using var sb = new Sandbox();
        var bak = Path.Combine(sb.Root, "bak");
        var lnk = Text(sb, @"menu\p.lnk", "before");
        // A fixed older name: the copy made by the restore gets its own folder.
        var folder = Path.Combine(bak, FolderBackup.ShortcutsPrefix + "2026_01_02_03_04_05_AM");
        var copy = Text(sb, Path.GetRelativePath(sb.Root, Path.Combine(folder, "p.lnk")), "before");
        Assert.True(FolderBackup.Remember(copy, lnk));
        File.WriteAllText(lnk, "after");

        var item = Assert.Single(BackupCatalog.List([bak]));
        Assert.Equal(BackupKind.Shortcuts, item.Kind);
        Assert.Equal(1, BackupCatalog.RestoreFolder(item, new ProtectedPaths(), Path.Combine(sb.Root, "_j")).Restored);
        Assert.Equal("before", File.ReadAllText(lnk));
        var kept = BackupCatalog.List([bak]).Single(b => b.Path != item.Path);
        Assert.Equal("after", File.ReadAllText(Assert.Single(BackupCatalog.FolderCopies(kept)).Path));
    }

    [Fact]
    public void A_folder_of_an_earlier_version_is_read_from_the_journal_and_counts_as_not_verified()
    {
        using var sb = new Sandbox();
        var journals = Path.Combine(sb.Root, "_j");
        var original = Path.Combine(sb.Root, "startup", "a.cmd");
        var folder = Path.Combine(sb.Root, "bak", "Startup 2026_01_02_03_04_05_PM");
        var copy = Text(sb, @"bak\Startup 2026_01_02_03_04_05_PM\a.cmd", "x");
        Text(sb, @"bak\Startup 2026_01_02_03_04_05_PM\stray.cmd", "x");
        using (var j = new OperationJournal("startup-delete", journals)) j.Record("move", original, true, backupRef: copy);

        var copies = FolderBackup.Read(folder, journals);
        Assert.All(copies, c => Assert.False(c.Trusted));
        Assert.Equal(original, copies.Single(c => c.Path == copy).OriginalPath, ignoreCase: true);
        Assert.Null(copies.Single(c => c.Path != copy).OriginalPath);
        var r = FolderBackup.Restore(folder, false, new ProtectedPaths(), journals);
        Assert.Equal(1, r.Restored);
        Assert.Equal("original location unknown", Assert.Single(r.Skipped).Reason);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public void A_copy_that_was_changed_does_not_reach_the_startup_folder_of_all_users()
    {
        using var sb = new Sandbox();
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        var dest = Path.Combine(common, "cleansuite-test-" + Guid.NewGuid().ToString("N") + ".txt");
        var copy = Text(sb, @"bak\Startup 2026_01_02_03_04_05_PM\a.txt", "x");
        Assert.True(FolderBackup.Remember(copy, dest));
        var folder = Path.GetDirectoryName(copy)!;
        Assert.True(Assert.Single(FolderBackup.Read(folder)).Trusted);
        File.WriteAllText(copy, "changed");
        var r = FolderBackup.Restore(folder, false, new ProtectedPaths(), Path.Combine(sb.Root, "_j"));
        Assert.Equal("startup folder", Assert.Single(r.Skipped).Reason);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void Only_old_backups_and_journals_with_CleanSuites_names_are_deleted()
    {
        using var sb = new Sandbox();
        var old = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 1, 12, 0, 0);
        string Old(string rel) => sb.File(rel, 1, old);
        string OldFolder(string rel) { Old(Path.Combine(rel, "x")); var d = Path.Combine(sb.Root, rel); Directory.SetLastWriteTimeUtc(d, old); return d; }
        string[] gone =
        [
            Old(@"b\Jnk 2026_01_01_03_04_05_PM.zip"), Old(@"b\Reg 2026_01_01_03_04_05_PM.reg"), OldFolder(@"b\Startup 2026_01_01_03_04_05_PM"),
            OldFolder(@"j\20260101_030405_006_history"),
        ];
        string[] kept =
        [
            Old(@"b\Jnk 2026_05_31_03_04_05_PM.zip"),                                  // recent by its name
            sb.File(@"b\Dup 2026_01_01_03_04_05_PM.zip", 1, now.ToUniversalTime()),    // changed lately
            Old(@"b\my notes.zip"), Old(@"b\ledger.tsv"), OldFolder(@"b\Photos"), OldFolder(@"j\notes"),
        ];
        Assert.Equal((3, 1), BackupRetention.DeleteOld(30, Path.Combine(sb.Root, "b"), Path.Combine(sb.Root, "j"), now));
        Assert.All(gone, p => Assert.False(Path.Exists(p), p));
        Assert.All(kept, p => Assert.True(Path.Exists(p), p));
        Assert.Equal((0, 0), BackupRetention.DeleteOld(30, Path.Combine(sb.Root, "missing"), Path.Combine(sb.Root, "missing"), now));
    }

    [Fact]
    public void Settings_are_swapped_in_whole()
    {
        using var sb = new Sandbox();
        var file = Path.Combine(sb.Root, "s", "ui.json");
        Assert.False(UiSettings.Load(file).DeleteOldBackups);                        // off unless the user turns it on
        new UiSettings { DeleteOldBackups = true, WindowWidth = 900 }.Save(file);
        new UiSettings { DeleteOldBackups = true, WindowWidth = 1000 }.Save(file);
        Assert.Equal((true, 1000d), (UiSettings.Load(file).DeleteOldBackups, UiSettings.Load(file).WindowWidth ?? 0));
        Assert.Equal([file], Directory.GetFiles(Path.GetDirectoryName(file)!));      // no temporary file left
    }

    [Fact]
    public void Explorer_gets_a_file_a_folder_or_the_nearest_parent()
    {
        using var sb = new Sandbox();
        var f = sb.File(@"d\a b.txt");
        var d = Path.GetDirectoryName(f)!;
        Assert.Equal($"/select,\"{f}\"", ShellOpen.Arguments(f));
        Assert.Equal($"\"{d}\"", ShellOpen.Arguments(d));
        Assert.Equal($"\"{d}\"", ShellOpen.Arguments(Path.Combine(d, "gone.txt")));
        Assert.Null(ShellOpen.Arguments(Path.Combine(d, "no", "gone.txt")));
        Assert.Null(ShellOpen.Arguments("a\" /root,C:"));
        Assert.Null(ShellOpen.Arguments(""));
    }
}
