using System.Collections;
using System.Windows.Controls;

namespace CleanSuite.App;

/// <summary>Gives a grid new rows without losing the column the user sorted by (a new ItemsSource resets it).</summary>
internal static class GridRows
{
    /// <param name="renew">Also when the rows are the same ones (their texts changed with the language).</param>
    public static void Set(DataGrid grid, IEnumerable rows, bool renew = false)
    {
        if (ReferenceEquals(grid.ItemsSource, rows) && !renew) return;
        var sorts = grid.Items.SortDescriptions.ToList();
        var arrows = grid.Columns.Select(c => c.SortDirection).ToList();
        grid.ItemsSource = null;
        grid.ItemsSource = rows;
        if (sorts.Count == 0) return;
        grid.Items.SortDescriptions.Clear();
        foreach (var s in sorts) grid.Items.SortDescriptions.Add(s);
        for (int i = 0; i < arrows.Count; i++) grid.Columns[i].SortDirection = arrows[i];
    }
}
