using System.Diagnostics;
using System.IO;
using CleanSuite.DiskUsage;

namespace CleanSuite.App.ViewModels;

/// <summary>The "This PC" node of the disk page.</summary>
public sealed class DiskComputer;

/// <summary>A drive or a folder the user added: what can be analysed, and its result once it is.</summary>
public sealed class DiskTarget(string path)
{
    public string Path { get; } = path;
    public DriveSpace? Space { get; internal set; }
    public DiskFolder? Root { get; internal set; }
    public bool Analyzing { get; internal set; }
    /// <summary>The analysis was cancelled or failed; it is not started again by itself.</summary>
    public bool Stopped { get; internal set; }
    public long Progress { get; internal set; }
    public bool IsDrive => Path.Length == 2 && Path[1] == ':';
}

/// <summary>The lists of a folder: its contents, the 100 largest files below it, and its extensions.</summary>
public sealed record DiskSnapshot(IReadOnlyList<DiskRow> Contents, IReadOnlyList<DiskRow> Top, IReadOnlyList<DiskScanner.ExtensionStat> Extensions)
{
    public static DiskSnapshot Of(DiskFolder f) => new(
        f.Folders.OrderByDescending(c => c.Size).Select(c => DiskRow.ForFolder(c, f))
            .Concat(f.Files.OrderByDescending(x => x.Size).Select(x => DiskRow.ForFile(x, f))).ToList(),
        DiskScanner.Largest(f).Select(x => DiskRow.ForFile(x, f, location: true)).ToList(),
        DiskScanner.Extensions(f));
}

public sealed record DiskRemoval(IReadOnlyList<string> Removed, IReadOnlyList<(string Path, string Reason)> Failed, int NoLongerEmpty = 0);

public enum EmptySearch { Found, Cancelled, Failed, NotStarted }

/// <summary>
/// Disk Analysis page: the drives and added folders, the selected item with Back, Forward and Up, one background analysis at a
/// time, the lists of every folder (computed once, off the UI thread), and removals to the Recycle Bin. A node is a
/// <see cref="DiskComputer"/>, a <see cref="DiskTarget"/> or a <see cref="DiskFolder"/>; the page shows them as a tree.
/// </summary>
public sealed class DiskViewModel
{
    public delegate (IReadOnlyList<string> Removed, IReadOnlyList<(string Path, string Reason)> Failed) Recycler(
        IReadOnlyList<(string Path, FileAttributes Attributes, bool IsRoot)> items);

    private readonly Func<IReadOnlyList<DriveSpace>> _drives;
    private readonly Func<string, Action<long>, CancellationToken, DiskFolder> _scan;
    private readonly Recycler _recycle;
    private readonly List<DiskTarget> _targets = new();
    /// <summary>Kept until the drive is analysed again or items are removed.</summary>
    private readonly Dictionary<DiskFolder, DiskSnapshot> _snapshots = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> _history = new();
    private int _historyIndex = -1;
    private DiskTarget? _analyzing;
    private CancellationTokenSource? _analysisCts;
    private CancellationTokenSource? _emptyCts;
    private int _renders, _renderVersion;

    /// <param name="drives">Tests replace the drives; default: those of this computer.</param>
    /// <param name="scan">Tests replace the analysis; default: <see cref="DiskScanner.Scan"/>.</param>
    /// <param name="recycle">Tests replace the removal; default: <see cref="DiskScanner.Recycle"/> (Recycle Bin, journaled).</param>
    public DiskViewModel(Func<IReadOnlyList<DriveSpace>>? drives = null, Func<string, Action<long>, CancellationToken, DiskFolder>? scan = null,
        Recycler? recycle = null)
    {
        _drives = drives ?? DiskScanner.Drives;
        _scan = scan ?? ((path, progress, ct) => DiskScanner.Scan(path, progress, ct));
        _recycle = recycle ?? (items => DiskScanner.Recycle(items));
    }

    public DiskComputer Computer { get; } = new();
    public IReadOnlyList<DiskTarget> Targets => _targets;
    public object? Selected { get; private set; }
    /// <summary>The analysed folder the page shows; null for This PC and for a drive that is not analysed.</summary>
    public DiskFolder? Current { get; private set; }
    public IReadOnlyList<EmptyRow> Empty { get; private set; } = Array.Empty<EmptyRow>();

    public bool IsAnalyzing => _analyzing != null;
    public bool IsSearching => _emptyCts != null;
    /// <summary>Items are being sent to the Recycle Bin (the window waits for it before closing).</summary>
    public bool IsChanging { get; private set; }
    public bool IsBusy => IsAnalyzing || _renders > 0 || IsChanging;

    /// <summary>What may be pressed changed.</summary>
    public event Action? BusyChanged;
    /// <summary>A running analysis has a new count.</summary>
    public event Action<DiskTarget>? Progressed;
    /// <summary>An unexpected error, and what was being done.</summary>
    public event Action<Exception, string>? Error;

    public void Cancel()
    {
        _analysisCts?.Cancel();
        _emptyCts?.Cancel();
    }

    // ---------------------------------------------------------------- targets

    /// <summary>(Re)reads the drives; drives already analysed keep their result, added folders stay after them.</summary>
    public void LoadDrives()
    {
        var old = _targets.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        var folders = _targets.Where(t => !t.IsDrive).ToList();
        _targets.Clear();
        foreach (var d in _drives())
        {
            var t = old.GetValueOrDefault(d.Root) ?? new DiskTarget(d.Root);
            t.Space = d;
            _targets.Add(t);
        }
        _targets.AddRange(folders);
    }

    public DiskTarget? Find(string path) => _targets.FirstOrDefault(x => x.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    public DiskTarget Add(string path)
    {
        if (Find(path) is { } known) return known;
        var t = new DiskTarget(path);
        _targets.Add(t);
        return t;
    }

    private static DiskFolder RootOf(DiskFolder f)
    {
        while (f.Parent != null) f = f.Parent;
        return f;
    }

    /// <summary>The drive or added folder a folder belongs to; null for a folder of an analysis that was replaced.</summary>
    public DiskTarget? TargetOf(DiskFolder f) => RootOf(f) is var root ? _targets.FirstOrDefault(t => ReferenceEquals(t.Root, root)) : null;

    /// <summary>The space of the drive a path is on, when that drive is known.</summary>
    public DriveSpace? SpaceOf(string path) => Path.GetPathRoot(path)?.TrimEnd('\\') is { } root ? _targets.FirstOrDefault(t =>
        t.IsDrive && t.Path.Equals(root, StringComparison.OrdinalIgnoreCase))?.Space : null;

    /// <summary>The folder or drive the page shows (null for This PC).</summary>
    public string? CurrentPath => Selected switch
    {
        DiskTarget t => t.IsDrive ? t.Path + "\\" : t.Path,
        DiskFolder f => f.FullPath,
        _ => null,
    };

    // ---------------------------------------------------------------- selection and navigation

    /// <param name="record">False when the selection comes from Back or Forward, or the same item is shown again.</param>
    public void Select(object node, bool record)
    {
        Selected = node;
        Current = node as DiskFolder ?? (node as DiskTarget)?.Root;
        if (!record || _historyIndex >= 0 && ReferenceEquals(_history[_historyIndex], node)) return;
        _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        _history.Add(node);
        if (_history.Count > 100) _history.RemoveAt(0);
        _historyIndex = _history.Count - 1;
    }

    /// <summary>False for a folder of an analysis that was replaced (Back and Forward skip it).</summary>
    private bool IsAlive(object node) => node switch
    {
        DiskComputer => true,
        DiskTarget t => _targets.Contains(t),
        DiskFolder f => TargetOf(f) != null,
        _ => false,
    };

    private int Neighbour(int step)
    {
        int i = _historyIndex + step;
        while (i >= 0 && i < _history.Count && !IsAlive(_history[i])) i += step;
        return i >= 0 && i < _history.Count ? i : -1;
    }

    public bool CanGoBack => Neighbour(-1) >= 0;
    public bool CanGoForward => Neighbour(+1) >= 0;

    /// <summary>Moves back (-1) or forward (+1) and returns the item to select, or null when there is none.</summary>
    public object? Go(int step)
    {
        if (Neighbour(step) is not (>= 0 and var i)) return null;
        _historyIndex = i;
        return _history[i];
    }

    /// <summary>What Up leads to: the parent folder, its drive or added folder, This PC; null at the top.</summary>
    public object? Parent => Selected switch
    {
        DiskFolder { Parent: { } p } f => p.Parent == null ? TargetOf(f) : p,
        DiskFolder or DiskTarget => Computer,
        _ => null,
    };

    // ---------------------------------------------------------------- analysis

    /// <summary>
    /// Analyses a drive or folder on a background thread; another one that is running is stopped. Returns the seconds it took, or
    /// null when it was stopped, failed (<see cref="Error"/>) or is already running.
    /// </summary>
    public async Task<double?> AnalyzeAsync(DiskTarget t)
    {
        if (t.Analyzing) return null;
        _analysisCts?.Cancel();
        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        _analysisCts = cts;
        _analyzing = t;
        t.Analyzing = true;
        t.Stopped = false;
        t.Progress = 0;
        BusyChanged?.Invoke();
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var sw = Stopwatch.StartNew();
        try
        {
            var root = await Task.Run(() => _scan(t.Path, n => dispatcher.BeginInvoke(() =>
            {
                if (!t.Analyzing || ct.IsCancellationRequested) return;
                t.Progress = n;
                Progressed?.Invoke(t);
            }), ct), ct);
            Forget(t.Root);
            t.Root = root;
            if (ReferenceEquals(Selected, t)) Current = root;
            return sw.Elapsed.TotalSeconds;
        }
        catch (OperationCanceledException) { t.Stopped = true; }
        catch (Exception ex) { t.Stopped = true; Error?.Invoke(ex, "disk analysis"); }
        finally
        {
            t.Analyzing = false;
            if (_analyzing == t) { _analyzing = null; _analysisCts = null; }
            cts.Dispose();
            BusyChanged?.Invoke();
        }
        return null;
    }

    /// <summary>Drops the result of a drive or folder, so that showing it analyses it again; false while it is being analysed.</summary>
    public bool Reset(DiskTarget t)
    {
        if (t.Analyzing) return false;
        Forget(t.Root);
        t.Root = null;
        t.Stopped = false;
        if (t.IsDrive) t.Space = _drives().FirstOrDefault(d => d.Root == t.Path) ?? t.Space;
        return true;
    }

    private void Forget(DiskFolder? root)
    {
        if (root == null) return;
        foreach (var k in _snapshots.Keys.Where(k => ReferenceEquals(RootOf(k), root)).ToList()) _snapshots.Remove(k);
    }

    /// <summary>
    /// The lists of the current folder, computed on a background thread the first time. Null when another folder was chosen
    /// meanwhile, or after an error.
    /// </summary>
    /// <param name="waiting">Called when they are not there yet (the page empties its lists).</param>
    public async Task<DiskSnapshot?> SnapshotAsync(DiskFolder f, Action? waiting = null)
    {
        int version = ++_renderVersion;
        if (!_snapshots.TryGetValue(f, out var snap))
        {
            waiting?.Invoke();
            _renders++;
            BusyChanged?.Invoke();
            try { snap = await Task.Run(() => DiskSnapshot.Of(f)); }
            catch (Exception ex) { Error?.Invoke(ex, "disk analysis view"); return null; }
            finally { _renders--; BusyChanged?.Invoke(); }
            if (TargetOf(f) != null) _snapshots[f] = snap;
        }
        return version == _renderVersion && ReferenceEquals(Current, f) ? snap : null;
    }

    // ---------------------------------------------------------------- removal

    /// <summary>Sends rows of the current folder to the Recycle Bin and takes them out of the analysis; null when it could not start or failed.</summary>
    public Task<DiskRemoval?> RemoveAsync(IReadOnlyList<DiskRow> rows)
    {
        if (Current is not { } current || TargetOf(current)?.Root is not { } root) return Task.FromResult<DiskRemoval?>(null);
        var items = rows.Select(r => (r.FullPath, r.Attributes, r.Folder?.IsRoot == true)).ToList();
        return ChangeAsync("disk analysis delete", () =>
        {
            var (removed, failed) = _recycle(items);
            return new DiskRemoval(removed, failed);
        }, done =>
        {
            DiskScanner.Forget(root, done.Removed);
            Forget(root);
        });
    }

    /// <summary>Finds the empty folders below the shown drive or folder.</summary>
    public async Task<EmptySearch> FindEmptyAsync()
    {
        if (IsChanging || IsSearching || CurrentPath is not { } path) return EmptySearch.NotStarted;
        var cts = new CancellationTokenSource();
        _emptyCts = cts;
        BusyChanged?.Invoke();
        try
        {
            var found = await Task.Run(() => EmptyFolderFinder.Find(path, EmptyFolderFinder.DefaultExcludes, ct: cts.Token), cts.Token);
            Empty = found.Select(p => new EmptyRow(p)).ToList();
            foreach (var r in Empty) r.PropertyChanged += (_, _) => BusyChanged?.Invoke();
            return EmptySearch.Found;
        }
        catch (OperationCanceledException) { return EmptySearch.Cancelled; }
        catch (Exception ex) { Error?.Invoke(ex, "empty folders"); return EmptySearch.Failed; }
        finally { _emptyCts = null; cts.Dispose(); BusyChanged?.Invoke(); }
    }

    /// <summary>Sends the empty folders to the Recycle Bin; one that received files since the search is left alone.</summary>
    public Task<DiskRemoval?> RemoveEmptyAsync(IReadOnlyList<EmptyRow> chosen) => ChangeAsync("empty folders delete", () =>
    {
        var still = chosen.Where(r => EmptyFolderFinder.IsEmptyTree(r.Path)).ToList();
        var (removed, failed) = _recycle(still.Select(r => (r.Path, FileAttributes.Directory, false)).ToList());
        return new DiskRemoval(removed, failed, chosen.Count - still.Count);
    }, done =>
    {
        var gone = new HashSet<string>(done.Removed, StringComparer.OrdinalIgnoreCase);
        Empty = Empty.Where(r => !gone.Contains(r.Path)).ToList();
    });

    private async Task<DiskRemoval?> ChangeAsync(string context, Func<DiskRemoval> work, Action<DiskRemoval> done)
    {
        if (IsChanging) return null;
        IsChanging = true;
        BusyChanged?.Invoke();
        try
        {
            var r = await Task.Run(work);
            done(r);
            return r;
        }
        catch (Exception ex) { Error?.Invoke(ex, context); return null; }
        finally { IsChanging = false; BusyChanged?.Invoke(); }
    }
}
