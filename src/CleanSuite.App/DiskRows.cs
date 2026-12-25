using System.IO;
using System.Windows;
using CleanSuite.App.Localization;
using CleanSuite.App.ViewModels;
using CleanSuite.DiskUsage;

namespace CleanSuite.App;

/// <summary>A drive row of This PC's overview.</summary>
public sealed class DiskDriveRow(string root, string label, DriveSpace d)
{
    public string Root { get; } = root;
    public string Label { get; } = label;
    public string Letter => "(" + Root + ")";
    public string Title => Label + " " + Letter;
    public FlowDirection LabelDirection { get; } = DiskView.DirectionOf(label);
    public long Total => d.Total;
    public long Used => d.Used;
    public long Free => d.Free;
    public double Percent => d.Total > 0 ? d.Used * 100.0 / d.Total : 0;
    public string CapacityText => Loc.FormatSize(d.Total);
    public string UsedText => Loc.FormatSize(d.Used);
    public string FreeText => Loc.FormatSize(d.Free);
    public string PercentText => Percent.ToString("0.0", Loc.Instance.NumberCulture) + "%";
}

/// <summary>A folder or file row (Folder contents / Top 100).</summary>
public sealed class DiskRow
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required long Size { get; init; }
    public required double Percent { get; init; }
    public required FileAttributes Attributes { get; init; }
    public DiskFolder? Folder { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public string Items { get; init; } = "";
    public string Files { get; init; } = "";
    public string Folders { get; init; } = "";
    public string Location { get; init; } = "";

    /// <summary>Folder or file icon (looked up when shown, on the UI thread).</summary>
    public object Icon => Application.Current.FindResource(Folder != null ? "Icon.Folder" : "Icon.File");
    public string SizeText => Loc.FormatSize(Size);
    public string PercentText => Percent.ToString("0.0", Loc.Instance.NumberCulture) + "%";
    public string ModifiedText => LastWriteUtc == default ? "" : Loc.FormatDate(LastWriteUtc.ToLocalTime());

    /// <summary>Hidden, system and read-only, spelled out in the UI language (the original shows "H S R").</summary>
    public string Attrib
    {
        get
        {
            var parts = new List<string>();
            if ((Attributes & FileAttributes.Hidden) != 0) parts.Add(Loc.T("DaAttr_Hidden"));
            if ((Attributes & FileAttributes.System) != 0) parts.Add(Loc.T("DaAttr_System"));
            if ((Attributes & FileAttributes.ReadOnly) != 0) parts.Add(Loc.T("DaAttr_ReadOnly"));
            return string.Join(Loc.Instance.IsRtl ? "، " : ", ", parts);
        }
    }

    public static DiskRow ForFolder(DiskFolder c, DiskFolder parent) => new()
    {
        Name = c.Name, FullPath = c.FullPath, Size = c.Size, Percent = DiskFolder.Share(c.Size, parent) * 100, Attributes = c.Attributes,
        Folder = c, LastWriteUtc = c.LastWriteUtc, Items = Loc.N0(c.ItemCount), Files = Loc.N0(c.FileCount), Folders = Loc.N0(c.FolderCount),
    };

    public static DiskRow ForFile(DiskFile f, DiskFolder scope, bool location = false) => new()
    {
        Name = f.Name, FullPath = f.FullPath, Size = f.Size, Percent = DiskFolder.Share(f.Size, scope) * 100, Attributes = f.Attributes,
        LastWriteUtc = f.LastWriteUtc, Location = location ? f.Parent.FullPath : "",
    };
}

public sealed record CategoryRow(FileCategory Category, string Name, long Size, long Count, long Total)
{
    public string SizeText => Loc.FormatSize(Size);
    public double Percent => Total > 0 ? Size * 100.0 / Total : 0;
    public string PercentText => Percent.ToString("0.0", Loc.Instance.NumberCulture) + "%";
}

public sealed record ExtensionRow(string Name, long CountValue, long Size, long Total)
{
    public string Count => Loc.N0(CountValue);
    public string SizeText => Loc.FormatSize(Size);
    public double Percent => Total > 0 ? Size * 100.0 / Total : 0;
    public string PercentText => Percent.ToString("0.0", Loc.Instance.NumberCulture) + "%";
}

/// <summary>An empty folder found by the search; checked by default (the original's default).</summary>
public sealed class EmptyRow(string path) : SelectableRow(true)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
}
