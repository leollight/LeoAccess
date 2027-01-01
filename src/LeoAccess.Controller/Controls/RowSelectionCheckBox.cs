using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LeoAccess.Controller.Controls;

/// <summary>
/// Row checkbox for Extended DataGrids. Plain click toggles the row without
/// clearing the other selections; Shift adds a range from the last clicked row.
/// </summary>
public sealed class RowSelectionCheckBox : CheckBox
{
    private static readonly ConditionalWeakTable<DataGrid, AnchorState> Anchors = new();

    public RowSelectionCheckBox()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Focusable = false;
        IsTabStop = false;
        Margin = new Thickness(2, 0, 2, 0);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(this);
        var grid = FindAncestor<DataGrid>(this);
        if (row is null || grid is null)
        {
            base.OnPreviewMouseLeftButtonDown(e);
            return;
        }

        if (grid.SelectionMode != DataGridSelectionMode.Extended)
        {
            row.IsSelected = !row.IsSelected;
            e.Handled = true;
            return;
        }

        var targetIndex = grid.Items.IndexOf(row.Item);
        if (targetIndex < 0)
        {
            e.Handled = true;
            return;
        }

        var anchor = Anchors.GetOrCreateValue(grid).Index;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && anchor >= 0)
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                grid.UnselectAll();

            var first = Math.Min(anchor, targetIndex);
            var last = Math.Max(anchor, targetIndex);
            for (var i = first; i <= last; i++)
            {
                if (i < grid.Items.Count && !grid.SelectedItems.Contains(grid.Items[i]))
                    grid.SelectedItems.Add(grid.Items[i]);
            }
        }
        else
        {
            row.IsSelected = !row.IsSelected;
        }

        SetAnchor(grid, targetIndex);
        grid.CurrentItem = row.Item;
        row.Focus();
        e.Handled = true;
    }

    /// <summary>Uses the most recent row/checkbox click as the Shift range anchor.</summary>
    public static void SetAnchor(DataGrid grid, int index)
    {
        if (grid is null)
            return;
        Anchors.GetOrCreateValue(grid).Index = index;
    }

    /// <summary>Clears the Shift anchor when a grid's selection is explicitly cleared.</summary>
    public static void ClearAnchor(DataGrid grid)
    {
        if (grid is null)
            return;
        Anchors.GetOrCreateValue(grid).Index = -1;
    }

    internal static int GetAnchorForTest(DataGrid grid) =>
        grid is null ? -1 : Anchors.GetOrCreateValue(grid).Index;

    private sealed class AnchorState
    {
        public int Index { get; set; } = -1;
    }

    private static T? FindAncestor<T>(DependencyObject? child) where T : DependencyObject
    {
        for (var current = child; current is not null; current = GetParent(current))
        {
            if (current is T match)
                return match;
        }
        return null;
    }

    private static DependencyObject? GetParent(DependencyObject current)
    {
        if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(current);
        return LogicalTreeHelper.GetParent(current)
            ?? (current is ContentElement content ? ContentOperations.GetParent(content) : null);
    }
}
