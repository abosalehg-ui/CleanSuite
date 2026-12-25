using System.Text.RegularExpressions;

namespace CleanSuite.Safety;

/// <summary>Registry keys a restore from an untrusted backup must not write.</summary>
public static partial class AutoStartKeys
{
    /// <summary>Reason recorded for a key kept out of a restore.</summary>
    public const string Refused = "starts programs; not restored from a backup CleanSuite did not make";

    /// <summary>
    /// Keys through which Windows starts programs or loads code: Run and RunOnce, policies, Winlogon, Image File Execution
    /// Options, AppInit (CurrentVersion\Windows), services, Session Manager, Active Setup, shell folders, shell hooks, the task
    /// cache, the command processor, the user's environment variables (PATH), the authentication packages of Control\Lsa and the
    /// programs and DLLs behind COM classes. A registry backup that CleanSuite did not write, or that changed since, never writes there:
    /// a file placed in the backup folder could otherwise install a program that runs at every sign-in.
    /// </summary>
    public static bool IsMatch(string key)
    {
        var k = "\\" + Normalize(key.Replace('/', '\\')) + "\\";
        return Parts.Any(p => k.Contains(p, StringComparison.OrdinalIgnoreCase)) || Shapes().IsMatch(k);
    }

    /// <summary>
    /// The key path as Windows opens it: repeated backslashes count as one ("…\\CurrentVersion\\\\Run" is the Run key), and those
    /// at the ends are dropped. The importer writes exactly the path that was checked.
    /// </summary>
    public static string Normalize(string key) => Backslashes().Replace(key, @"\").Trim('\\');

    [GeneratedRegex(@"\\{2,}")]
    private static partial Regex Backslashes();

    /// <summary>Keys that are recognised by their place or shape rather than by a fixed piece of the path.</summary>
    [GeneratedRegex(@"^\\HKEY_CURRENT_USER\\Environment\\|^\\HKEY_USERS\\[^\\]+\\Environment\\|\\(CurrentControlSet|ControlSet\d+)\\Services\\"
        + @"|\\CLSID\\[^\\]+\\(InprocServer(32)?|InprocHandler(32)?|LocalServer(32)?|TreatAs)\\", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Shapes();

    private static readonly string[] Parts =
    [
        @"\CurrentVersion\Run\", @"\CurrentVersion\RunOnce\", @"\CurrentVersion\RunOnceEx\", @"\CurrentVersion\RunServices\",
        @"\CurrentVersion\RunServicesOnce\", @"\CurrentVersion\Policies\", @"\Windows NT\CurrentVersion\Winlogon\",
        @"\Windows NT\CurrentVersion\Image File Execution Options\", @"\Windows NT\CurrentVersion\Windows\",
        @"\Windows NT\CurrentVersion\SilentProcessExit\", @"\Windows NT\CurrentVersion\Schedule\TaskCache\",
        @"\Control\Session Manager\", @"\Control\Lsa\",
        @"\Software\Policies\", @"\Active Setup\Installed Components\", @"\Explorer\Shell Folders\", @"\Explorer\User Shell Folders\",
        @"\Explorer\ShellServiceObjectDelayLoad\", @"\Explorer\Browser Helper Objects\", @"\Terminal Server\Install\",
        @"\Command Processor\",
    ];

    /// <summary>
    /// The key filter for importing <paramref name="regFile"/>: null (everything allowed) for a backup CleanSuite wrote and that is
    /// unchanged since (<see cref="BackupLedger"/>), otherwise <see cref="IsMatch"/>.
    /// </summary>
    public static Func<string, bool>? FilterFor(string regFile) => BackupLedger.Status(regFile) == BackupTrust.Verified ? null : IsMatch;
}
