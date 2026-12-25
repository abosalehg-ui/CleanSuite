using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CleanSuite.App.Localization;
using CleanSuite.App.Theming;
using CleanSuite.App.ViewModels;
using CleanSuite.DiskUsage;

namespace CleanSuite.App;

/// <summary>
/// Disk Analysis, laid out like the original: a folder tree that starts at "This PC" with every drive (and folders the user
/// adds), and the views of the selected item. Selecting This PC shows every drive's capacity; selecting a drive or folder
/// analyses it at once (read-only, in the background, while the rest of the tree stays usable) and then shows its Overview
/// (largest folders and files, size by file type, both as pie charts), Folder contents, File types and Top 100 files. An
/// analysed drive is kept, so returning to it is instant; Analyze runs it again. Back, Forward and Up move through the tree.
/// The state (targets, navigation, analysis, lists, removals) is in <see cref="DiskViewModel"/>; this class shows it as a tree.
/// </summary>
public partial class DiskView : UserControl, IToolPage
{
    private readonly DiskViewModel _vm = new();
    private readonly TreeViewItem _computerItem = new();
    private readonly Dictionary<DiskTarget, TreeViewItem> _items = new();
    private bool _navigating;
    private DiskSnapshot? _shown;
    private bool _started;

    public DiskView()
    {
        InitializeComponent();
        _computerItem.Tag = _vm.Computer;
        _vm.BusyChanged += UpdateBusy;
        _vm.Progressed += t => { if (_vm.Selected == t) UpdatePending(t); };
        _vm.Error += (ex, context) => { SetStatus(""); UiErrors.Show(Owner, ex, context); };
        Tree.Items.Add(_computerItem);
        LoadDrives();
        Loc.Instance.LanguageChanged += (_, _) => { RefreshHeaders(); if (_vm.Selected is { } node) Show(node, record: false); };
        ThemeManager.ThemeChanged += (_, _) => { if (_vm.Selected is { } node) Show(node, record: false); };    // chart colours are stepped per theme
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            _computerItem.IsExpanded = true;
            _computerItem.IsSelected = true;
            // Developer aids: "--auto-scan" with "--scan <folder>" adds and analyses that folder when the tab is shown (for
            // --snapshot checks); "--disk-view <n>" opens that view (0 overview, 1 contents, 2 file types, 3 largest files, 4 empty folders).
            if (StartArgs.AutoScan && StartArgs.ScanFolders.Count > 0) AddTarget(StartArgs.ScanFolders[0].TrimEnd('\\'));
            var args = Environment.GetCommandLineArgs();
            int view = Array.IndexOf(args, "--disk-view");
            if (view >= 0 && view + 1 < args.Length && int.TryParse(args[view + 1], out var n) && n >= 0 && n < Views.Items.Count)
                Dispatcher.BeginInvoke(() => SelectView(n), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };
    }

    // ---------------------------------------------------------------- IToolPage

    /// <summary>True while an analysis, a view computation or a delete runs (the snapshot aid waits for it).</summary>
    public bool IsBusy => _vm.IsBusy;

    /// <summary>True while items are being sent to the Recycle Bin; the window waits for it before closing.</summary>
    public bool IsChanging => _vm.IsChanging;

    public Button? ScanButton => AnalyzeButton;
    Button? IToolPage.CancelButton => CancelButton;
    public void CancelWork() => _vm.Cancel();

    private Window Owner => Window.GetWindow(this)!;

    private void SelectView(int index)
    {
        if (Views.Items[index] is TabItem { Visibility: Visibility.Visible } tab) tab.IsSelected = true;
    }

    // ---------------------------------------------------------------- tree

    /// <summary>(Re)reads the drives under This PC; drives already analysed keep their result.</summary>
    private void LoadDrives()
    {
        _vm.LoadDrives();
        var selected = _vm.Selected;
        _computerItem.Items.Clear();
        _items.Clear();
        foreach (var t in _vm.Targets) AddItem(t);
        RefreshHeaders();
        if (selected is DiskTarget st) (_items.GetValueOrDefault(st) ?? _computerItem).IsSelected = true;
    }

    private void AddItem(DiskTarget t)
    {
        _items[t] = TargetItem(t);
        _items[t].Header = TargetHeader(t);
        _computerItem.Items.Add(_items[t]);
    }

    private TreeViewItem TargetItem(DiskTarget t)
    {
        var item = new TreeViewItem { Tag = t, ToolTip = t.Path };
        if (t.Root != null) FillChildren(item, t.Root);
        return item;
    }

    private void AddTarget(string path)
    {
        var t = _vm.Add(path);
        if (!_items.ContainsKey(t)) AddItem(t);
        Select(t);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog();
        if (dlg.ShowDialog(Owner) == true) AddTarget(dlg.FolderName.TrimEnd('\\'));
    }

    private static readonly object Placeholder = new();

    private static void FillChildren(TreeViewItem item, DiskFolder f)
    {
        item.Items.Clear();
        foreach (var c in f.Folders.OrderByDescending(c => c.Size)) item.Items.Add(FolderItem(c));
    }

    private static TreeViewItem FolderItem(DiskFolder f)
    {
        var item = new TreeViewItem { Header = FolderHeader(f), Tag = f, ToolTip = f.FullPath };
        if (f.Folders.Count > 0) item.Items.Add(Placeholder);
        item.Expanded += (_, _) =>
        {
            if (item.Items.Count == 1 && item.Items[0] == Placeholder) FillChildren(item, f);
        };
        return item;
    }

    /// <summary>Icon, name and, once known, size, each its own element so right-to-left layout keeps them in order.</summary>
    private static StackPanel Header(string iconKey, string name, string? detail, string? suffix = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new ContentControl { Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0) };
        icon.SetResourceReference(StyleProperty, "Icon");
        icon.SetResourceReference(TagProperty, iconKey);
        panel.Children.Add(icon);
        panel.Children.Add(new TextBlock { Text = name, FlowDirection = DirectionOf(name), VerticalAlignment = VerticalAlignment.Center });
        if (suffix != null) panel.Children.Add(new TextBlock { Text = suffix, FlowDirection = FlowDirection.LeftToRight, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
        if (detail != null)
        {
            var d = new TextBlock { Text = detail, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            d.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedFg");
            panel.Children.Add(d);
        }
        return panel;
    }

    /// <summary>A name in Arabic script reads right-to-left, any other name left-to-right (folder and file names keep their order).</summary>
    internal static FlowDirection DirectionOf(string s) =>
        s.Any(c => c is >= (char)0x0590 and <= (char)0x08FF or >= (char)0xFB1D and <= (char)0xFEFC) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    private static object FolderHeader(DiskFolder f) =>
        Header("Icon.Folder", f.Name, Loc.FormatSize(f.Size) + "  ·  " + Pct(f.ShareOfParent) + (f.Inaccessible ? "  ·  " + Loc.T("DaInaccessible") : ""));

    private static object TargetHeader(DiskTarget t)
    {
        var detail = t.Root != null ? Loc.FormatSize(t.Root.Size) : t.Analyzing ? Loc.T("DaAnalyzingShort") : null;
        // An added folder shows its name (the full path is the tool tip and the caption), so the tree stays narrow.
        return t.IsDrive ? Header("Icon.Drive", DriveLabel(t), detail, "(" + t.Path + ")") : Header("Icon.Folder", Path.GetFileName(t.Path), detail);
    }

    /// <summary>The drive's label, or what Explorer calls an unlabelled drive of its type.</summary>
    private static string DriveLabel(DiskTarget t) => t.Space is { Label.Length: > 0 } s ? s.Label : Loc.T(t.Space?.Type switch
    {
        DriveType.Removable => "DaRemovable",
        DriveType.Network => "DaNetworkDrive",
        DriveType.CDRom => "DaCdDrive",
        _ => "DaLocalDisk",
    });

    private static string Title(DiskTarget t) => t.IsDrive ? $"{DriveLabel(t)} ({t.Path})" : t.Path;

    private void RefreshHeaders()
    {
        _computerItem.Header = Header("Icon.Computer", Loc.T("DaComputer"), null);
        foreach (var (t, item) in _items)
        {
            item.Header = TargetHeader(t);
            RefreshFolderHeaders(item);
        }
    }

    private static void RefreshFolderHeaders(TreeViewItem parent)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is DiskFolder f) item.Header = FolderHeader(f);
            RefreshFolderHeaders(item);
        }
    }

    private void Select(object node)
    {
        switch (node)
        {
            case DiskComputer: _computerItem.IsSelected = true; _computerItem.BringIntoView(); break;
            case DiskTarget t: _computerItem.IsExpanded = true; _items[t].IsSelected = true; _items[t].BringIntoView(); break;
            case DiskFolder f: SelectInTree(f); break;
        }
    }

    private void SelectInTree(DiskFolder target)
    {
        var t = _vm.TargetOf(target);
        if (t == null) return;
        if (ReferenceEquals(target, t.Root)) { Select(t); return; }
        var chain = new Stack<DiskFolder>();
        for (var x = target; x.Parent != null; x = x.Parent) chain.Push(x);
        _computerItem.IsExpanded = true;
        ItemsControl parent = _items[t];
        TreeViewItem? node = null;
        foreach (var f in chain)
        {
            ((TreeViewItem)parent).IsExpanded = true;
            node = parent.Items.OfType<TreeViewItem>().FirstOrDefault(i => i.Tag == f);
            if (node == null) return;
            parent = node;
        }
        if (node != null) { node.IsSelected = true; node.BringIntoView(); }
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeViewItem { Tag: { } tag }) Show(tag, record: !_navigating);
    }

    // ---------------------------------------------------------------- navigation (Back, Forward, Up)

    private void Go(int step)
    {
        if (_vm.Go(step) is not { } node) return;
        _navigating = true;
        try { Select(node); }
        finally { _navigating = false; }
        UpdateNavButtons();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Go(-1);
    private void Forward_Click(object sender, RoutedEventArgs e) => Go(+1);
    private void Up_Click(object sender, RoutedEventArgs e) { if (_vm.Parent is { } p) Select(p); }

    private void UpdateNavButtons()
    {
        BackButton.IsEnabled = _vm.CanGoBack;
        ForwardButton.IsEnabled = _vm.CanGoForward;
        UpButton.IsEnabled = _vm.Parent != null;
    }

    /// <summary>Alt+← / Alt+→ / Alt+↑ move through the tree as in Explorer (the arrows follow the reading direction); Delete removes the selected rows.</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Left or Key.Right or Key.Up)
        {
            bool rtl = Loc.Instance.IsRtl;
            if (key == Key.Up) Up_Click(this, e);
            else Go((key == Key.Left) != rtl ? -1 : +1);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && key == Key.Delete && e.OriginalSource is DependencyObject d
                 && (IsInside(d, ContentsGrid) || IsInside(d, TopGrid)) && DeleteButton.IsEnabled)
        {
            Delete_Click(this, e);
            e.Handled = true;
        }
    }

    private static bool IsInside(DependencyObject d, DependencyObject ancestor)
    {
        for (var x = d; x != null; x = x is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x == ancestor) return true;
        return false;
    }

    // ---------------------------------------------------------------- showing the selected item

    private void Show(object node, bool record)
    {
        _vm.Select(node, record);
        _shown = null;
        switch (node)
        {
            case DiskComputer: ShowComputer(); break;
            case DiskTarget t when t.Root != null: ShowFolder(t.Root, t); break;
            case DiskTarget t:
                ShowPending(t);
                if (!t.Analyzing && !t.Stopped) StartAnalysis(t);
                break;
            case DiskFolder f: ShowFolder(f, _vm.TargetOf(f)); break;
        }
        UpdateNavButtons();
        UpdateButtons();
    }

    /// <summary>Which groups and tabs the selected kind of item has: This PC and a pending drive only show the Overview.</summary>
    private void Layout(bool computer, bool pending, bool folder, bool hasPath)
    {
        DrivesGroup.Visibility = computer ? Visibility.Visible : Visibility.Collapsed;
        PendingGroup.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        LargestGroup.Visibility = TypesGroup.Visibility = folder ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tab in new[] { ContentsTab, TypesTab, TopTab }) tab.Visibility = folder ? Visibility.Visible : Visibility.Collapsed;
        EmptyTab.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
        if (Views.SelectedItem is TabItem { Visibility: not Visibility.Visible } || Views.SelectedItem == null) OverviewTab.IsSelected = true;
    }

    private void SetFacts(params (string Label, string Value)[] facts)
    {
        var labels = new[] { Fact1Label, Fact2Label, Fact3Label };
        var values = new[] { Fact1Value, Fact2Value, Fact3Value };
        for (int i = 0; i < 3; i++)
        {
            bool on = i < facts.Length;
            labels[i].Visibility = values[i].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on) continue;
            labels[i].Text = facts[i].Label;
            values[i].Text = facts[i].Value;
        }
    }

    private void ShowComputer()
    {
        Layout(computer: true, pending: false, folder: false, hasPath: false);
        CaptionText.Text = Loc.T("DaComputer");
        var drives = _vm.Targets.Where(t => t.Space != null).Select(t => t.Space!).ToList();
        long total = drives.Sum(d => d.Total), used = drives.Sum(d => d.Used), free = drives.Sum(d => d.Free);
        SetFacts((Loc.T("DaTotalSize"), Loc.FormatSize(total)),
                 (Loc.T("DaOccupied"), Loc.F("DaUsedValue", Loc.FormatSize(used), Percent(used, total))),
                 (Loc.T("DaDrivesLabel"), Loc.N0(drives.Count)));
        DrivesGrid.ItemsSource = _vm.Targets.Where(t => t.Space != null).Select(t => new DiskDriveRow(t.Path, DriveLabel(t), t.Space!)).ToList();
        SpaceChart.Slices = SpaceSlices(used, free);
        SpaceText.Text = Loc.F("DaFreeTotal", Loc.FormatSize(free), Loc.FormatSize(total));
        SetStatus(Loc.T("DaComputerStatus"));
    }

    private static IReadOnlyList<ChartSlice> SpaceSlices(long used, long free)
    {
        long total = used + free;
        return
        [
            new ChartSlice(Loc.T("DaUsedSlice"), used, Loc.FormatSize(used), Percent(used, total) + "%", DonutChart.SlotBrush(0)),
            new ChartSlice(Loc.T("DaFreeSlice"), free, Loc.FormatSize(free), Percent(free, total) + "%", DonutChart.SlotBrush(3)),
        ];
    }

    private static string Percent(long part, long whole) =>
        (whole > 0 ? part * 100.0 / whole : 0).ToString("0.0", Loc.Instance.NumberCulture);

    private void ShowPending(DiskTarget t)
    {
        Layout(computer: false, pending: true, folder: false, hasPath: true);
        CaptionText.Text = Title(t);
        if (t.Space is { } s)
        {
            SetFacts((Loc.T("DaPath"), t.Path + "\\"), (Loc.T("DaColCapacity"), Loc.FormatSize(s.Total)),
                     (Loc.T("DaOccupied"), Loc.F("DaUsedValue", Loc.FormatSize(s.Used), Percent(s.Used, s.Total))));
            PendingChart.Slices = SpaceSlices(s.Used, s.Free);
            PendingChart.Visibility = Visibility.Visible;
            SpaceText.Text = Loc.F("DaFreeTotal", Loc.FormatSize(s.Free), Loc.FormatSize(s.Total));
        }
        else
        {
            SetFacts((Loc.T("DaPath"), t.Path));
            PendingChart.Visibility = Visibility.Collapsed;
            SpaceText.Text = SpaceOf(t.Path);
        }
        UpdatePending(t);
    }

    private void UpdatePending(DiskTarget t)
    {
        PendingProgress.Visibility = t.Analyzing ? Visibility.Visible : Visibility.Collapsed;
        PendingText.Text = t.Analyzing ? (t.Progress > 0 ? Loc.F("DaPendingCount", Loc.N0(t.Progress)) : Loc.T("DaPendingStart"))
                         : t.Stopped ? Loc.T("DaPendingStopped") : Loc.T("DaPendingStart");
        SetStatus(t.Analyzing ? Loc.F("DaAnalyzingCount", Loc.N0(t.Progress)) : t.Stopped ? Loc.T("ScanCancelled") : "");
    }

    /// <summary>Free and total space of the drive a path is on, for the status bar.</summary>
    private string SpaceOf(string path)
    {
        return _vm.SpaceOf(path) is { } s ? Loc.F("DaFreeTotal", Loc.FormatSize(s.Free), Loc.FormatSize(s.Total)) : "";
    }

    private void ShowFolder(DiskFolder f, DiskTarget? t)
    {
        Layout(computer: false, pending: false, folder: true, hasPath: true);
        bool top = t != null && ReferenceEquals(f, t.Root);
        CaptionText.Text = top ? Title(t!) : f.Name;
        // As the original: a drive's occupied space is its used share of the capacity; a folder's is its share of the parent.
        string pct = top && t!.Space is { } s ? Percent(s.Used, s.Total) : (f.ShareOfParent * 100).ToString("0.0", Loc.Instance.NumberCulture);
        SetFacts((Loc.T("DaPath"), f.FullPath),
                 (Loc.T("DaSizeLabel"), Loc.FormatSize(f.Size)),
                 (Loc.T("DaOccupied"), Loc.F("DaOccupiedValue", pct, Loc.N0(f.FileCount), Loc.N0(f.FolderCount))));
        SpaceText.Text = SpaceOf(f.FullPath);
        SetStatus(f.Inaccessible ? Loc.T("DaInaccessibleFolder") : Loc.F("DaDone", Loc.N0(f.FileCount), Loc.N0(f.FolderCount), Loc.FormatSize(f.Size)));
        RenderFolder(f);
    }

    /// <summary>Shows the folder's views; the first time they are computed in the background (the whole subtree is walked).</summary>
    private async void RenderFolder(DiskFolder f)
    {
        if (await _vm.SnapshotAsync(f, ClearViews) is not { } snap) return;
        _shown = snap;
        ContentsGrid.ItemsSource = snap.Contents;
        TopGrid.ItemsSource = snap.Top;
        var cats = Enumerable.Range(0, FileCategories.Count)
            .Select(i => new CategoryRow((FileCategory)i, Loc.T("DaCat_" + (FileCategory)i), f.CategorySize[i], f.CategoryCount[i], f.Size)).ToList();
        CategoryGrid.ItemsSource = cats;
        CategoryGrid.SelectedItem = cats.OrderByDescending(c => c.Size).First();
        RenderOverview(f, snap, cats);
        UpdateButtons();
    }

    private void ClearViews()
    {
        ContentsGrid.ItemsSource = TopGrid.ItemsSource = CategoryGrid.ItemsSource = ExtensionGrid.ItemsSource = null;
        FolderLegend.ItemsSource = TypeLegend.ItemsSource = null;
        FolderChart.Slices = TypeChart.Slices = null;
    }

    /// <summary>
    /// Overview: the largest folders and files (the seven largest items with their colours, the rest as "Other") and the size
    /// by file type, each a list next to a pie chart; every type keeps its colour whatever the folder.
    /// </summary>
    private void RenderOverview(DiskFolder f, DiskSnapshot snap, IReadOnlyList<CategoryRow> cats)
    {
        string Share(long v) => Percent(v, f.Size) + "%";
        var items = snap.Contents.Where(r => r.Size > 0).ToList();
        var parts = new List<ChartSlice>();
        int shown = Math.Min(items.Count, items.Count > DonutChart.SlotCount ? DonutChart.SlotCount - 1 : DonutChart.SlotCount);
        for (int i = 0; i < shown; i++)
        {
            var r = items[i];
            parts.Add(new ChartSlice(r.Name, r.Size, Loc.FormatSize(r.Size), Share(r.Size), DonutChart.SlotBrush(i))
            { Icon = r.Icon, Target = r.Folder, CountText = r.Folder != null ? Loc.F("DaFilesShort", Loc.N0(r.Folder.FileCount)) : "" });
        }
        var rest = items.Skip(shown).ToList();
        if (rest.Count > 0)
        {
            long size = rest.Sum(r => r.Size);
            parts.Add(new ChartSlice(Loc.F("DaOtherItems", Loc.N0(rest.Count)), size, Loc.FormatSize(size), Share(size), DonutChart.OtherBrush));
        }
        FolderChart.Slices = parts;
        FolderLegend.ItemsSource = parts;

        var types = cats.Where(c => c.Size > 0).OrderByDescending(c => c.Size)
            .Select(c => new ChartSlice(c.Name, c.Size, Loc.FormatSize(c.Size), c.PercentText,
                c.Category == FileCategory.Others ? DonutChart.OtherBrush : DonutChart.SlotBrush((int)c.Category))
            { CountText = Loc.F("DaFilesShort", Loc.N0(c.Count)), Target = c.Category })
            .ToList();
        TypeChart.Slices = types;
        TypeLegend.ItemsSource = types;
    }

    private void Legend_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FolderLegend.SelectedItem is ChartSlice { Target: DiskFolder f }) SelectInTree(f);
    }

    private void Legend_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FolderLegend.SelectedItem is ChartSlice { Target: DiskFolder f }) { SelectInTree(f); e.Handled = true; }
    }

    private void TypeLegend_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TypeLegend.SelectedItem is not ChartSlice { Target: FileCategory c }) return;
        TypesTab.IsSelected = true;
        CategoryGrid.SelectedItem = CategoryGrid.Items.OfType<CategoryRow>().FirstOrDefault(r => r.Category == c);
    }

    private void Category_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_shown == null || CategoryGrid.SelectedItem is not CategoryRow c) { ExtensionGrid.ItemsSource = null; return; }
        ExtensionGrid.ItemsSource = _shown.Extensions.Where(x => x.Category == c.Category)
            .Select(x => new ExtensionRow(x.Extension.Length == 0 ? Loc.T("DaNoExtension") : x.Extension, x.Count, x.Size, c.Size)).ToList();
    }

    private void Drives_DoubleClick(object sender, MouseButtonEventArgs e) => OpenDriveRow();

    private void Drives_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OpenDriveRow();
        e.Handled = true;
    }

    private void OpenDriveRow()
    {
        if (DrivesGrid.SelectedItem is DiskDriveRow r && _vm.Targets.FirstOrDefault(t => t.Path == r.Root) is { } t) Select(t);
    }

    private void Views_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Views)) UpdateButtons();
    }

    // ---------------------------------------------------------------- analysis

    /// <summary>
    /// Analyses a drive or folder in the background. One analysis runs at a time: choosing another drive that is not analysed
    /// yet stops the running one (it can be started again with Analyze). The rest of the page stays usable meanwhile.
    /// </summary>
    private async void StartAnalysis(DiskTarget t)
    {
        var running = _vm.AnalyzeAsync(t);
        RefreshHeader(t);
        if (_vm.Selected == t) UpdatePending(t);
        var seconds = await running;
        if (seconds is { } s && t.Root is { } root)
        {
            if (_items.TryGetValue(t, out var item)) FillChildren(item, root);
            if (_vm.Selected == t) Show(t, record: false);
            if (_vm.Selected == t || _vm.Selected is DiskFolder f && _vm.TargetOf(f) == t)
                SetStatus(Loc.F("DaDoneTime", Loc.N0(root.FileCount), Loc.N0(root.FolderCount), Loc.FormatSize(root.Size), s.ToString("0.0", Loc.Instance.NumberCulture)));
        }
        else if (_vm.Selected == t && t.Root == null) UpdatePending(t);
        RefreshHeader(t);
    }

    private void RefreshHeader(DiskTarget t)
    {
        if (_items.TryGetValue(t, out var item)) item.Header = TargetHeader(t);
    }

    /// <summary>Analyze: This PC reads the drives again; a drive or folder (or a folder inside one) is analysed again.</summary>
    private void Analyze_Click(object sender, RoutedEventArgs e)
    {
        switch (_vm.Selected)
        {
            case DiskComputer or null:
                LoadDrives();
                ShowComputer();
                break;
            case DiskTarget t: Reanalyze(t); break;
            case DiskFolder f when _vm.TargetOf(f) is { } t: Reanalyze(t); break;
        }
    }

    private void Reanalyze(DiskTarget t)
    {
        if (!_vm.Reset(t)) return;
        _items[t].IsSelected = true;               // a folder of the old result disappears with it
        _items[t].Items.Clear();
        Show(t, record: false);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelWork();

    // ---------------------------------------------------------------- busy state and buttons

    private void UpdateBusy()
    {
        Progress.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = _vm.IsAnalyzing || _vm.IsSearching;
        AnalyzeButton.IsEnabled = !IsChanging && !(_vm.Selected is DiskTarget { Analyzing: true });
        AddFolderButton.IsEnabled = !IsChanging;
        FindEmptyButton.IsEnabled = !IsChanging && !_vm.IsSearching;
        DeleteEmptyButton.IsEnabled = !IsChanging && !_vm.IsSearching && _vm.Empty.Any(x => x.Selected);
        UpdateButtons();
    }

    private void SetStatus(string text) => Bidi.SetText(StatusText, text);

    private DataGrid? ActiveGrid => ContentsTab.IsSelected ? ContentsGrid : TopTab.IsSelected ? TopGrid : null;

    private List<DiskRow> SelectedRows() => ActiveGrid?.SelectedItems.OfType<DiskRow>().ToList() ?? new List<DiskRow>();

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        var rows = SelectedRows();
        OpenButton.IsEnabled = rows.Count == 1 || (rows.Count == 0 && _vm.CurrentPath != null);
        DeleteButton.IsEnabled = rows.Count > 0 && !IsChanging;
        ReportButton.IsEnabled = _vm.Current != null && !IsChanging;
        AnalyzeButton.IsEnabled = !IsChanging && !(_vm.Selected is DiskTarget { Analyzing: true });
    }

    private void Contents_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ContentsGrid.SelectedItem is DiskRow { Folder: { } f }) SelectInTree(f);
        else if (ContentsGrid.SelectedItem is DiskRow) Open_Click(sender, e);
    }

    private void Top_DoubleClick(object sender, MouseButtonEventArgs e) => Open_Click(sender, e);

    // ---------------------------------------------------------------- actions

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        ShellOpen.Reveal(rows.Count == 1 ? rows[0].FullPath : _vm.CurrentPath);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (IsChanging || _vm.Current is not { } keep || _vm.TargetOf(keep) is not { Root: { } root } t) return;
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var blocked = rows.Select(r => (r, Why: DiskScanner.DeleteBlocked(r.FullPath, r.Attributes, r.Folder?.IsRoot == true))).Where(x => x.Why != null).ToList();
        if (blocked.Count == rows.Count)
        {
            Loc.Show(Owner, Loc.F("DaDeleteBlocked", Loc.Ltr(blocked[0].r.FullPath)), Loc.T("TabDisk"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var size = rows.Sum(r => r.Size);
        if (Loc.Show(Owner, Loc.F("DaDeleteConfirm", Loc.N0(rows.Count), Loc.FormatSize(size)), Loc.T("DaDeleteTitle"), MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        SetStatus(Loc.T("DaDeleting"));
        if (await _vm.RemoveAsync(rows) is not { } done) return;
        FillChildren(_items[t], root);
        RefreshHeaders();
        if (ReferenceEquals(keep, root)) Show(t, record: false); else SelectInTree(keep);
        var msg = Loc.F("DaDeleted", Loc.N0(done.Removed.Count));
        if (done.Failed.Count > 0) msg += "\n" + Loc.F("DaNotDeleted", Loc.N0(done.Failed.Count), Loc.Reason(done.Failed[0].Reason));
        Loc.Show(Owner, msg, Loc.T("TabDisk"), MessageBoxButton.OK, done.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ---------------------------------------------------------------- empty folders (the original "Find Empty Folders")

    private async void FindEmpty_Click(object sender, RoutedEventArgs e)
    {
        SetStatus(Loc.T("DaFindingEmpty"));
        switch (await _vm.FindEmptyAsync())
        {
            case EmptySearch.Found:
                EmptyGrid.ItemsSource = _vm.Empty;
                SetStatus(Loc.F("DaEmptyFound", Loc.N0(_vm.Empty.Count)));
                break;
            case EmptySearch.Cancelled: SetStatus(Loc.T("ScanCancelled")); break;
        }
    }

    private async void DeleteEmpty_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _vm.Empty.Where(r => r.Selected).ToList();
        if (IsChanging || chosen.Count == 0) return;
        if (Loc.Show(Owner, Loc.F("DaDeleteEmptyConfirm", Loc.N0(chosen.Count)), Loc.T("DaDeleteTitle"), MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        EmptyGrid.IsReadOnly = true;
        var done = await _vm.RemoveEmptyAsync(chosen);
        EmptyGrid.IsReadOnly = false;
        if (done == null) return;
        EmptyGrid.ItemsSource = _vm.Empty;
        var msg = Loc.F("DaDeleted", Loc.N0(done.Removed.Count));
        if (done.NoLongerEmpty > 0) msg += Environment.NewLine + Loc.F("DaNoLongerEmpty", Loc.N0(done.NoLongerEmpty));
        if (done.Failed.Count > 0) msg += Environment.NewLine + Loc.F("DaNotDeleted", Loc.N0(done.Failed.Count), Loc.Reason(done.Failed[0].Reason));
        Loc.Show(Owner, msg, Loc.T("TabDisk"), MessageBoxButton.OK, done.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private void Report_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Current is not { } current) return;
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "report.txt", Filter = Loc.T("DaReportFilter") + " (*.txt)|*.txt" };
        if (dlg.ShowDialog(Owner) != true) return;
        var drives = _vm.Targets.Where(t => t.Space is { Type: DriveType.Fixed }).Select(t => t.Space!);
        var text = DiskScanner.Report(drives, [current], Loc.FormatSize);
        try { File.WriteAllText(dlg.FileName, text, new System.Text.UTF8Encoding(true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Loc.Show(Owner, Loc.F("SaveFailed", ex.Message), Loc.T("TabDisk"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Loc.Show(Owner, Loc.F("DaReportSaved", Loc.Ltr(dlg.FileName)), Loc.T("TabDisk"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static string Pct(double share) => (share * 100).ToString("0.0", Loc.Instance.NumberCulture) + "%";
}
