using CleanSuite.App.Localization;
using CleanSuite.App.ViewModels;
using CleanSuite.History;
using CleanSuite.Junk;
using CleanSuite.RegistryClean;
using CleanSuite.Safety;
using CleanSuite.Scheduler;

namespace CleanSuite.Tests;

/// <summary>A clean stopped half-way says what it did and what remains, in every engine and on the pages. Temp sandboxes and a private registry hive only.</summary>
public class CancelTests
{
    private sealed class CancellingBin(CancellationTokenSource cts) : IRecycleBin
    {
        public IReadOnlyList<string> Recycle(IReadOnlyList<string> paths, bool silent)
        {
            foreach (var p in paths) File.Delete(p);
            cts.Cancel();
            return Array.Empty<string>();
        }
    }

    private sealed class CallbackAction(Func<ActionResult> run) : HistoryAction
    {
        public override string Kind => "test";
        public override ActionResult Execute(CleanSuite.History.ExecutionContext ctx) => run();
    }

    private sealed class CancellingRoots(IRegistryRoots inner, CancellationTokenSource cts) : IRegistryRoots
    {
        public Microsoft.Win32.RegistryKey Root(RegHive hive) { cts.Cancel(); return inner.Root(hive); }
    }

    private static HistoryAction Action(string target, Func<ActionResult> run) => new CallbackAction(run) { ItemKey = "t", Target = target };

    private static RemovalItem Item(string file) => new(file, new FileInfo(file).Length, File.GetLastWriteTimeUtc(file));

    [Fact]
    public void A_file_clean_stops_between_batches_and_counts_what_is_gone()
    {
        using var sb = new Sandbox();
        using var cts = new CancellationTokenSource();
        var files = new[] { sb.File("a.tmp", 3), sb.File("b.tmp", 4) };
        using var journal = new OperationJournal("t", Path.Combine(sb.Root, "_j"));
        var r = new FileRemover(new CancellingBin(cts), new ProtectedPaths()).Remove(files.Select(Item).ToList(), RemovalMode.RecycleBin, journal,
            batchSize: 1, ct: cts.Token);
        Assert.True(r.Cancelled);
        Assert.Equal((1, 3L), (r.Deleted, r.BytesFreed));
        Assert.False(File.Exists(files[0]));
        Assert.True(File.Exists(files[1]));
    }

    [Fact]
    public void A_zip_backup_that_is_cancelled_leaves_no_half_archive()
    {
        using var sb = new Sandbox();
        var f = sb.File("a.tmp", 3);
        var bak = Path.Combine(sb.Root, "bak");
        using var journal = new OperationJournal("t", Path.Combine(sb.Root, "_j"));
        Assert.ThrowsAny<OperationCanceledException>(() => JunkBackupArchive.Create(bak, [Item(f)], journal, out _, new CancellationToken(true)));
        Assert.Empty(Directory.Exists(bak) ? Directory.GetFiles(bak, "*.zip") : []);
        Assert.True(File.Exists(f));
    }

    [Fact]
    public void A_file_is_checked_again_right_before_its_deletion_and_the_refusal_is_journaled()
    {
        using var sb = new Sandbox();
        var item = Item(sb.File("a.tmp", 3));
        using var journal = new OperationJournal("t", Path.Combine(sb.Root, "_j"));
        var r = new FileRemover(protectedPaths: new ProtectedPaths()).Remove([item, item], RemovalMode.Permanent, journal);
        Assert.Equal(1, r.Deleted);
        Assert.Equal("no longer exists", Assert.Single(r.Failed).Reason);
        Assert.Equal(["delete", "skip"], OperationJournal.Read(journal.FilePath).Select(e => e.Action));
        Assert.Equal(2, journal.Count);
    }

    [Fact]
    public void An_erase_history_run_returns_what_remains_and_journals_silent_failures()
    {
        using var sb = new Sandbox();
        using var cts = new CancellationTokenSource();
        var actions = new[]
        {
            Action("1", () => new ActionResult(true, null, 10)),
            Action("2", () => ActionResult.Fail("why")),
            Action("3", () => { cts.Cancel(); throw new OperationCanceledException(); }),
            Action("4", () => throw new InvalidOperationException("must not run")),
        };
        var r = new HistoryExecutor(new ProtectedPaths(), Path.Combine(sb.Root, "_j"), backupFolder: Path.Combine(sb.Root, "_bak")).Execute(actions, cts.Token);
        Assert.True(r.Cancelled);
        Assert.Equal((1, 10L), (r.Succeeded, r.BytesFreed));
        Assert.Equal(["3", "4"], r.Remaining.Select(a => a.Target));
        Assert.Contains(OperationJournal.Read(r.JournalPath), e => e.Target == "2" && e.Error == "why");
    }

    [Fact]
    public void A_registry_clean_returns_what_remains()
    {
        using var sb = new Sandbox();
        using var roots = new AppHiveRegistryRoots(Path.Combine(sb.Root, "t.hiv"));
        using (var k = roots.Root(RegHive.CurrentUser).CreateSubKey(@"Software\V")) { k.SetValue("a", "1"); k.SetValue("b", "2"); }
        RegFinding Finding(string name, string data) => new()
        {
            Category = RegCategory.UserEntries, Hive = RegHive.CurrentUser, Key = @"Software\V", ValueName = name, Data = data, RawValue = data,
            Target = RegTargetKind.Value, Reason = "InvalidPath", ReasonText = "missing",
        };
        using var cts = new CancellationTokenSource();
        var r = new RegistryCleaner(new CancellingRoots(roots, cts), Path.Combine(sb.Root, "_j"), Path.Combine(sb.Root, "_bak"))
            .Clean([Finding("a", "1"), Finding("b", "2")], cts.Token);
        Assert.True(r.Cancelled);
        Assert.Equal(1, r.Removed);
        Assert.Equal("b", Assert.Single(r.Remaining).ValueName);
        Assert.NotNull(r.BackupPath);
        using var after = roots.Root(RegHive.CurrentUser).OpenSubKey(@"Software\V")!;
        Assert.Equal(["b"], after.GetValueNames());
    }

    [Fact]
    public void A_scheduled_run_stops_after_a_step_that_was_cancelled()
    {
        var runner = new ScheduledRunner(new Dictionary<ScheduledTasks, Func<CancellationToken, StepResult>>
        {
            [ScheduledTasks.Junk] = _ => new StepResult(ScheduledTasks.Junk, 9, 4, 0, Cancelled: true),
            [ScheduledTasks.Registry] = _ => throw new InvalidOperationException("must not run"),
        });
        var step = Assert.Single(runner.Run(ScheduledTasks.Junk | ScheduledTasks.Registry));
        Assert.True(step.Cancelled);
        Assert.Equal(4, step.Done);
    }

    [Fact]
    public async Task The_history_page_keeps_the_rows_that_were_not_reached()
    {
        var actions = new[] { "a", "b", "c" }.Select(t => Action(t, () => ActionResult.Ok)).ToList();
        var plan = new HistoryPlan();
        plan.Actions.AddRange(actions);
        var vm = new HistoryViewModel(_ => plan, (chosen, _) => new HistoryRunResult { Succeeded = 1, Cancelled = true, Remaining = chosen.Skip(1).ToList(), JournalPath = "j" })
        { Confirm = _ => true };
        await vm.ScanCommand.ExecuteAsync();
        vm.SelectAllCommand.Execute(null);
        await vm.CleanCommand.ExecuteAsync();
        Assert.True(vm.WasCancelled);
        Assert.True(vm.CleanWasCancelled);
        Assert.Equal(1, vm.CancelledRemoved);
        Assert.Equal(["b", "c"], vm.Rows.Select(r => r.Action.Target));
        Assert.StartsWith(Loc.T("CleanCancelled"), vm.CancelledText());
        Assert.NotEqual(Loc.T("CleanCancelled"), vm.CancelledText());                 // followed by what was done

        await vm.ScanCommand.ExecuteAsync();                                         // the next operation starts clean
        Assert.False(vm.WasCancelled);
        Assert.False(vm.CleanWasCancelled);
        Assert.Equal(0, vm.CancelledRemoved);
    }

    [Fact]
    public async Task A_cancelled_scan_is_not_reported_as_a_cancelled_clean()
    {
        var vm = new HistoryViewModel(_ => throw new OperationCanceledException());
        await vm.ScanCommand.ExecuteAsync();
        Assert.True(vm.WasCancelled);
        Assert.False(vm.CleanWasCancelled);
        Assert.Equal(Loc.T("ScanCancelled"), vm.CancelledText());
    }
}
