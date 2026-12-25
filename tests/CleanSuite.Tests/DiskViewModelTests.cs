using CleanSuite.App;
using CleanSuite.App.ViewModels;
using CleanSuite.DiskUsage;

namespace CleanSuite.Tests;

/// <summary>Disk analysis page: targets, Back/Forward/Up, one analysis at a time, the lists of a folder, removals. Temp sandboxes and fakes only.</summary>
public class DiskViewModelTests
{
    private static DiskViewModel Vm(Func<string, Action<long>, CancellationToken, DiskFolder>? scan = null, DiskViewModel.Recycler? recycle = null) =>
        new(() => [new DriveSpace("X:", "Data", 1000, 400), new DriveSpace("Y:", "", 10, 5)], scan, recycle ?? Deleting);

    private static (IReadOnlyList<string>, IReadOnlyList<(string, string)>) Deleting(IReadOnlyList<(string Path, FileAttributes Attributes, bool IsRoot)> items)
    {
        foreach (var (p, _, _) in items) if (Directory.Exists(p)) Directory.Delete(p, true); else File.Delete(p);
        return (items.Select(i => i.Path).ToList(), Array.Empty<(string, string)>());
    }

    [Fact]
    public void Drives_keep_their_result_when_they_are_read_again_and_added_folders_stay()
    {
        var vm = Vm();
        vm.LoadDrives();
        var x = vm.Find("x:")!;
        var folder = vm.Add(@"X:\Work");
        Assert.Same(folder, vm.Add(@"x:\work"));
        vm.LoadDrives();
        Assert.Equal([x, vm.Find("Y:")!, folder], vm.Targets);
        Assert.True(x.IsDrive);
        Assert.False(folder.IsDrive);
        Assert.Equal(400, vm.SpaceOf(@"X:\Work\a")!.Free);
        Assert.Null(vm.SpaceOf(@"Q:\a"));
        vm.Select(x, record: true);
        Assert.Equal(@"X:\", vm.CurrentPath);
    }

    [Fact]
    public async Task Back_forward_and_up_follow_the_visited_items_and_skip_replaced_ones()
    {
        using var sb = new Sandbox();
        sb.File(@"a\b\f.bin", 5);
        var vm = Vm();
        vm.Select(vm.Computer, record: true);
        Assert.Null(vm.Parent);
        Assert.False(vm.CanGoBack);
        var t = vm.Add(sb.Root);
        vm.Select(t, record: true);
        Assert.NotNull(await vm.AnalyzeAsync(t));
        Assert.Same(t.Root, vm.Current);
        var a = t.Root!.Folders.Single();
        var b = a.Folders.Single();
        vm.Select(b, record: true);
        Assert.Same(a, vm.Parent);
        vm.Select(a, record: true);
        Assert.Same(t, vm.Parent);
        Assert.Same(t, vm.TargetOf(b));

        Assert.Same(b, vm.Go(-1));
        vm.Select(b, record: false);
        Assert.True(vm.CanGoForward);
        Assert.Same(a, vm.Go(+1));
        vm.Select(a, record: false);

        Assert.True(vm.Reset(t));                                                    // analysed again: a and b belong to the old result
        Assert.Null(t.Root);
        Assert.Same(t, vm.Go(-1));
        vm.Select(t, record: false);
        Assert.False(vm.CanGoForward);
        Assert.Same(vm.Computer, vm.Parent);
    }

    [Fact]
    public async Task A_second_analysis_stops_the_first_and_errors_are_reported()
    {
        using var started = new ManualResetEventSlim();
        var vm = Vm((path, _, ct) =>
        {
            if (path == "bad") throw new IOException("disk gone");
            if (path == "slow") { started.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }
            return new DiskFolder(path, path, null, default, default);
        });
        var errors = new List<string>();
        vm.Error += (e, context) => errors.Add(context + ": " + e.Message);
        var (slow, fast, bad) = (vm.Add("slow"), vm.Add("fast"), vm.Add("bad"));
        var first = vm.AnalyzeAsync(slow);
        started.Wait();
        Assert.True(vm.IsBusy && slow.Analyzing);
        Assert.Null(await vm.AnalyzeAsync(slow));                                    // already running
        Assert.False(vm.Reset(slow));
        Assert.NotNull(await vm.AnalyzeAsync(fast));
        Assert.Null(await first);
        Assert.True(slow.Stopped);
        Assert.NotNull(fast.Root);
        Assert.Null(await vm.AnalyzeAsync(bad));
        Assert.True(bad.Stopped);
        Assert.Equal(["disk analysis: disk gone"], errors);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task The_lists_of_a_folder_are_kept_until_something_is_removed()
    {
        using var sb = new Sandbox();
        sb.File(@"d\small.txt", 10);
        var big = sb.File("big.mp3", 100);
        var vm = Vm();
        var t = vm.Add(sb.Root);
        vm.Select(t, record: true);
        await vm.AnalyzeAsync(t);
        var root = t.Root!;
        int waits = 0;
        var snap = await vm.SnapshotAsync(root, () => waits++);
        Assert.Equal(2, snap!.Contents.Count);
        Assert.Equal(big, snap.Top[0].FullPath);
        Assert.Same(snap, await vm.SnapshotAsync(root, () => waits++));
        Assert.Equal(1, waits);

        var done = await vm.RemoveAsync(snap.Contents.Where(r => r.FullPath == big).ToList());
        Assert.Equal([big], done!.Removed);
        Assert.False(vm.IsChanging);
        Assert.Equal(10, root.Size);
        Assert.Single((await vm.SnapshotAsync(root, () => waits++))!.Contents);
        Assert.Equal(2, waits);

        vm.Select(vm.Computer, record: true);
        Assert.Null(await vm.SnapshotAsync(root));                                   // another item was chosen meanwhile
        Assert.Null(await vm.RemoveAsync([]));                                       // nothing analysed is shown
    }

    [Fact]
    public async Task An_empty_folder_that_received_a_file_is_left_alone()
    {
        var recycled = new List<string>();
        using var sb = new Sandbox();
        var (keep, go) = (Path.Combine(sb.Root, "keep"), Path.Combine(sb.Root, "go"));
        Directory.CreateDirectory(keep);
        Directory.CreateDirectory(go);
        var vm = Vm(recycle: items => { recycled.AddRange(items.Select(i => i.Path)); return Deleting(items); });
        Assert.Equal(EmptySearch.NotStarted, await vm.FindEmptyAsync());             // This PC: no folder chosen
        sb.File(@"keep\new.txt");
        var done = await vm.RemoveEmptyAsync([new EmptyRow(keep), new EmptyRow(go)]);
        Assert.Equal(1, done!.NoLongerEmpty);
        Assert.Equal([go], recycled);
        Assert.True(Directory.Exists(keep));
    }

    [Fact]
    public void A_deep_tree_with_one_file_at_its_end_is_not_empty()
    {
        using var sb = new Sandbox();
        var deep = "t" + string.Concat(Enumerable.Repeat(@"\d", 40));
        sb.File(Path.Combine(deep, "f.txt"));
        var empty = Directory.CreateDirectory(Path.Combine(sb.Root, "t", "d", "e", "e", "e")).Parent!.Parent!.FullName;
        Assert.Equal([empty], EmptyFolderFinder.Find(sb.Root, protectedPaths: new CleanSuite.Safety.ProtectedPaths()));
    }
}
