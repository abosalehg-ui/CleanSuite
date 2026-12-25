using CleanSuite.Safety;

namespace CleanSuite.History;

public sealed class HistoryRunResult
{
    public int Succeeded { get; init; }
    public long BytesFreed { get; init; }
    public IReadOnlyList<(HistoryAction Action, string Reason)> Failed { get; init; } = Array.Empty<(HistoryAction, string)>();
    public required string JournalPath { get; init; }
    /// <summary>.reg backup of every registry change of the session, or null when the registry was not changed.</summary>
    public string? RegistryBackupPath { get; init; }
    /// <summary>The run was stopped before its end; what was done until then is counted above, the rest is in <see cref="Remaining"/>.</summary>
    public bool Cancelled { get; init; }
    /// <summary>Actions a cancelled run did not carry out.</summary>
    public IReadOnlyList<HistoryAction> Remaining { get; init; } = Array.Empty<HistoryAction>();
}

/// <summary>Executes reviewed History actions in order, journaling every change and backing up the registry first.</summary>
public sealed class HistoryExecutor
{
    private readonly ProtectedPaths _protected;
    private readonly string? _journalBase;
    private readonly IRegistryRoots _registry;
    private readonly string? _backupFolder;
    private readonly IProcessProbe _processes;

    /// <summary>Reason when the browser was started after the analysis: its open databases are left alone.</summary>
    public const string BrowserRunning = "the browser is running";

    public HistoryExecutor(ProtectedPaths? protectedPaths = null, string? journalBase = null,
        IRegistryRoots? registry = null, string? backupFolder = null, IProcessProbe? processes = null)
    {
        _protected = protectedPaths ?? ForHistory();
        _journalBase = journalBase;
        _registry = registry ?? WindowsRegistryRoots.Instance;
        _backupFolder = backupFolder;
        _processes = processes ?? new SystemProcessProbe();
    }

    /// <summary>
    /// The system guard plus the explicit exceptions the History items need inside System32/SysWOW64 (exact folders
    /// from the original's rules: print spool, WMI and service logs, font cache, .NET logs of the system profile).
    /// </summary>
    public static ProtectedPaths ForHistory()
    {
        var p = ProtectedPaths.ForCurrentSystem();
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (sys.Length == 0 || win.Length == 0) return p;
        foreach (var rel in new[] { @"spool\PRINTERS", @"wbem\Logs", "LogFiles", "FNTCACHE.DAT",
                                    @"config\systemprofile\AppData\Local\Microsoft\CLR_v4.0",
                                    @"config\systemprofile\AppData\Local\Microsoft\CLR_v4.0_32" })
            p.Allow(Path.Combine(sys, rel));
        foreach (var rel in new[] { @"SysWOW64\config\systemprofile\AppData\Local\Microsoft\CLR_v4.0",
                                    @"SysWOW64\config\systemprofile\AppData\Local\Microsoft\CLR_v4.0_32" })
            p.Allow(Path.Combine(win, rel));
        return p;
    }

    public HistoryRunResult Execute(IReadOnlyList<HistoryAction> actions, CancellationToken ct = default)
    {
        using var journal = new OperationJournal("history", _journalBase);
        using var regBackup = new RegBackupWriter(_backupFolder, journal);
        var ctx = new ExecutionContext
        {
            Journal = journal, Protected = _protected, Cancellation = ct, Registry = _registry, RegistryBackup = regBackup,
        };
        int ok = 0;
        long freed = 0;
        var failed = new List<(HistoryAction, string)>();
        var running = new Dictionary<string, (long Asked, bool Running)>(StringComparer.OrdinalIgnoreCase);
        bool explorerStopped = false;
        int next = 0;
        for (; next < actions.Count && !ct.IsCancellationRequested; next++)
        {
            var a = actions[next];
            int journaled = journal.Count;
            ActionResult r;
            try { r = IsBlocked(a, running) ? ActionResult.Fail(BrowserRunning) : a.Execute(ctx); }
            catch (OperationCanceledException) { break; }                       // an action stops only before its change is made (SQL is rolled back)
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                r = ActionResult.Fail(e.Message);
            }
            // Every refusal and failure is journaled, also by an action that only returns its reason.
            if (!r.Success && journal.Count == journaled) journal.Record(a.Kind, a.Target, false, error: r.Error);
            if (a is StopExplorerAction && r.Success) explorerStopped = true;
            if (a is StartExplorerAction && r.Success) explorerStopped = false;
            if (r.Success) { ok++; freed += r.BytesFreed; }
            else failed.Add((a, r.Error ?? "failed"));
        }
        var remaining = actions.Skip(next).ToList();
        // A cancel must not leave the user without a desktop.
        if (explorerStopped && remaining.OfType<StartExplorerAction>().FirstOrDefault() is { } start && start.Execute(ctx).Success) remaining.Remove(start);
        return new HistoryRunResult
        {
            Succeeded = ok, BytesFreed = freed, Failed = failed, JournalPath = journal.FilePath, RegistryBackupPath = regBackup.FilePath,
            Cancelled = remaining.Count > 0, Remaining = remaining,
        };
    }

    /// <summary>
    /// True when the program the action must not disturb is running now. Asked again before every database change; deleting
    /// thousands of cache files reuses an answer for up to a second, because each question lists all processes.
    /// </summary>
    private bool IsBlocked(HistoryAction a, Dictionary<string, (long Asked, bool Running)> known)
    {
        if (a.BlockedBy is not { } exe) return false;
        long now = Environment.TickCount64;
        if (a is DeleteFileAction or RemoveFolderIfEmptyAction && known.TryGetValue(exe, out var k) && now - k.Asked < 1000) return k.Running;
        bool running = _processes.IsRunning(exe);
        known[exe] = (now, running);
        return running;
    }
}
