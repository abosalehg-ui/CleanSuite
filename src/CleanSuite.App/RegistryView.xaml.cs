using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CleanSuite.App.Localization;
using CleanSuite.App.ViewModels;
using CleanSuite.Compat;
using CleanSuite.RegistryClean;

namespace CleanSuite.App;

/// <summary>
/// Registry tab (Clean System Registry): scan (read-only), review, remove the checked entries after a .reg backup, and
/// restore a backup.
/// </summary>
public partial class RegistryView : UserControl, IToolPage
{
    private readonly RegistryViewModel _vm;

    public RegistryView()
    {
        InitializeComponent();
        _vm = new RegistryViewModel(Options);
        _vm.Confirm = chosen => Loc.Show(Owner, Loc.F("RgConfirm", Loc.N0(chosen.Count)), Loc.T("RgConfirmTitle"), MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        _vm.Error += ex => { UiErrors.Show(Owner, ex, "registry"); Render(); };
        _vm.Scanned += Render;
        _vm.Cleaned += ShowCleaned;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(_vm.IsBusy) or nameof(_vm.Rows)) Render(); };
        DataContext = _vm;
        Loc.Instance.LanguageChanged += (_, _) => Render(renew: true);
        Render();
        // Developer aid: "--auto-scan" starts the (read-only) analysis when this tab is shown, for --snapshot checks.
        Loaded += (_, _) =>
        {
            if (!_autoStarted && IsVisible && StartArgs.AutoScan) { _autoStarted = true; _vm.ScanCommand.Execute(null); }
        };
    }

    private bool _autoStarted;

    /// <summary>True while an analysis or clean is running (the snapshot aid waits for it).</summary>
    public bool IsBusy => _vm.IsBusy || _restoring;

    Button? IToolPage.ScanButton => ScanButton;
    Button? IToolPage.CancelButton => CancelButton;
    public void CancelWork() => _vm.Cancel();

    /// <summary>True while entries are being removed or a backup restored; the window waits for it before closing.</summary>
    public bool IsChanging => _vm.IsChanging || _restoring;

    private bool _restoring;

    private Window Owner => Window.GetWindow(this)!;

    private RegScanOptions Options()
    {
        // CleanSuite's built-in protection list always applies; the ignore lists shipped with the original program
        // (Data\Ignore_Reg) are added when that program is installed, and the user's own lists (Ignore_Reg in
        // %LocalAppData%\CleanSuite). The original's settings are not used.
        return new RegScanOptions
        {
            Thorough = ThoroughBox.IsChecked == true,
            IgnoreFolders = IgnoreWords.DefaultFolders(AceRegistrySettings.IgnoreFolder(AceInstallation.Locate())),
        };
    }

    private void Render() => Render(renew: false);

    private void Render(bool renew)
    {
        GridRows.Set(Grid, _vm.Rows, renew);
        Grid.IsReadOnly = _vm.IsBusy;                                       // no ticking while a scan or clean runs
        ThoroughBox.IsEnabled = !_vm.IsBusy;
        Progress.Visibility = _vm.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        var result = _vm.Result;
        if (_vm.IsBusy) StatusText.Text = Loc.T(_vm.IsChanging ? "RgCleaning" : "RgScanning");
        else if (_vm.WasCancelled) Theming.Bidi.SetText(StatusText, _vm.CancelledText()
            + (_vm.CleanWasCancelled && _vm.LastBackup != null ? " " + Loc.F("RgBackupAt", Loc.Ltr(_vm.LastBackup)) : ""));
        else if (result == null)
        {
            StatusText.Text = Loc.T("RgIntro");
            WarningText.Visibility = Visibility.Collapsed;
        }
        else
        {
            Theming.Bidi.SetText(StatusText, Loc.F("RgCount", Loc.N0(result.Findings.Count), Loc.N0(result.Ignored.Count))
                              + (result.Unreadable.Count > 0 ? " · " + Loc.F("RgUnreadable", Loc.N0(result.Unreadable.Count)) : "")
                              + (_vm.LastBackup != null ? " · " + Loc.F("RgBackupAt", Loc.Ltr(_vm.LastBackup)) : ""));
            WarningText.Text = Loc.T("RgWarning");
            WarningText.Visibility = _vm.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowCleaned(RegCleanResult res)
    {
        var msg = (res.Cancelled ? Loc.T("CleanCancelled") + "\n\n" : "") + Loc.F("RgCleaned", Loc.N0(res.Removed));
        if (res.Skipped.Count > 0) msg += "\n" + Loc.F("RgSkipped", Loc.N0(res.Skipped.Count));
        if (res.Failed.Count > 0) msg += "\n" + Loc.F("RgFailed", Loc.N0(res.Failed.Count), Loc.Reason(res.Failed[0].Reason));
        if (res.BackupPath != null) msg += "\n\n" + Loc.F("RgBackupAt", Loc.Ltr(res.BackupPath));
        Loc.Show(Owner, msg, Loc.T("TabRegistry"), MessageBoxButton.OK, res.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private void Compactor_Click(object sender, RoutedEventArgs e) => new RegistryCompactWindow { Owner = Owner }.ShowDialog();

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBusy || _restoring) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Loc.T("RgRegFilter") + " (*.reg)|*.reg",
            InitialDirectory = CleanSuite.Safety.CleanSuitePaths.Backups,
        };
        if (dlg.ShowDialog(Owner) != true) return;
        if (Loc.Show(Owner, Loc.F("RgRestoreConfirm", Loc.Ltr(dlg.FileName)), Loc.T("RgRestore"), MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var file = dlg.FileName;
        _restoring = true;
        try
        {
            var (n, refused) = await Task.Run(() => (new RegistryCleaner().Restore(file, out var r), r));
            var msg = Loc.F("RgRestored", Loc.N0(n));
            if (refused.Count > 0)
                msg += "\n\n" + Loc.F("RgRestoreRefused", Loc.N0(refused.Count)) + "\n" + string.Join("\n", refused.Take(6).Select(k => "• " + Loc.Ltr(k)));
            Loc.Show(Owner, msg, Loc.T("RgRestore"), MessageBoxButton.OK, refused.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidDataException or FormatException)
        {
            var reason = ex is UnauthorizedAccessException or System.Security.SecurityException ? Loc.T("R_Admin") : ex.Message;
            Loc.Show(Owner, Loc.F("RgRestoreFailed", reason), Loc.T("RgRestore"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) { UiErrors.Show(Owner, ex, "registry restore"); }
        finally { _restoring = false; }
    }
}

/// <summary>One finding in the grid (texts in the current UI language).</summary>
public sealed class RegistryRow(RegFinding finding) : SelectableRow(finding.IgnoredBy == null)
{
    public RegFinding Finding { get; } = finding;

    /// <summary>Contains an ignore word (shown, not selected).</summary>
    public bool Marked => Finding.IgnoredBy != null;

    public string CategoryText => Loc.T("Rc_" + Finding.Category);

    public string ProblemText
    {
        get
        {
            var key = "Rr_" + Finding.Reason;
            var t = Loc.T(key);
            return t == key ? Finding.ReasonText : t;
        }
    }

    public string ValueText => Finding.Target == RegTargetKind.Key ? Loc.T("RgWholeKey")
        : Finding.ValueName.Length == 0 ? Loc.T("RgDefaultValue") : Finding.ValueName;

    public string Tip => Finding.ReasonText + (Finding.IgnoredBy is { } w ? "\n" + Loc.F("RgIgnoredBy", w) : "");
}
