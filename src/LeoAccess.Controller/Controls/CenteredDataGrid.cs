using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;

namespace LeoAccess.Controller.Controls;

/// <summary>
/// DataGrid with a scoped TextBlock style so every generated cell value is centred under its
/// heading and wraps instead of forcing horizontal scrolling. Only this grid's cells are affected.
/// When <see cref="SelectionKeyPath"/> is set, the selected item keys survive live refreshes.
/// </summary>
public sealed class CenteredDataGrid : DataGrid
{
    public static readonly DependencyProperty SelectionKeyPathProperty = DependencyProperty.Register(
        nameof(SelectionKeyPath),
        typeof(string),
        typeof(CenteredDataGrid),
        new PropertyMetadata(null, (d, _) => ((CenteredDataGrid)d).ClearRememberedSelection()));

    private readonly HashSet<string> _rememberedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _restoringSelection;
    private bool _preserveKeysThroughItemsChange;
    private bool _restoreScheduled;
    private bool _suppressDragSweep;
    private Point _plainClickOrigin;

    public CenteredDataGrid()
    {
        var textStyle = new Style(typeof(TextBlock));
        textStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
        textStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        textStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        textStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(1)));
        Resources[typeof(TextBlock)] = textStyle;
    }

    public string? SelectionKeyPath
    {
        get => (string?)GetValue(SelectionKeyPathProperty);
        set => SetValue(SelectionKeyPathProperty, value);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject checkboxSource
            && FindAncestor<RowSelectionCheckBox>(checkboxSource) is not null)
        {
            // The checkbox owns the click; let it toggle without the row handler
            // collapsing an existing multi-selection.
            return;
        }

        if (SelectionMode == DataGridSelectionMode.Single
            && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            && e.OriginalSource is DependencyObject singleSource
            && FindAncestor<DataGridRow>(singleSource) is { } singleRow
            && singleRow.IsSelected)
        {
            // Native Single mode cannot Ctrl+Click the selected row to clear it.
            singleRow.IsSelected = false;
            SelectedItem = null;
            e.Handled = true;
            return;
        }

        var row = e.OriginalSource is DependencyObject source
            ? FindAncestor<DataGridRow>(source)
            : null;
        if (row is not null && SelectionMode == DataGridSelectionMode.Extended)
        {
            var index = Items.IndexOf(row.Item);
            if (index >= 0)
                RowSelectionCheckBox.SetAnchor(this, index);
        }

        _suppressDragSweep = row is not null
            && SelectionMode == DataGridSelectionMode.Extended
            && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        _plainClickOrigin = e.GetPosition(this);

        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_suppressDragSweep && e.LeftButton == MouseButtonState.Pressed)
        {
            var position = e.GetPosition(this);
            if (Math.Abs(position.X - _plainClickOrigin.X) >= 1
                || Math.Abs(position.Y - _plainClickOrigin.Y) >= 1)
            {
                // A plain row click must never turn into WPF's native drag-range
                // selection, especially while a preview panel changes layout above it.
                e.Handled = true;
                return;
            }
        }

        base.OnMouseMove(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _suppressDragSweep = false;
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _suppressDragSweep = false;
        base.OnLostMouseCapture(e);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        if (SelectionKeyPath is null || _restoringSelection)
            return;

        if (SelectedItems.Count > 0)
        {
            _rememberedKeys.Clear();
            foreach (var item in SelectedItems)
            {
                if (KeyFor(item) is { Length: > 0 } key)
                    _rememberedKeys.Add(key);
            }
            _preserveKeysThroughItemsChange = false;
        }
        else if (!_preserveKeysThroughItemsChange && Items.Count > 0)
        {
            // User explicitly cleared selection (empty space/Ctrl+Click/Esc), not a refresh.
            _rememberedKeys.Clear();
            RowSelectionCheckBox.ClearAnchor(this);
        }
    }

    protected override void OnItemsChanged(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        _preserveKeysThroughItemsChange =
            SelectionKeyPath is not null && _rememberedKeys.Count > 0;
        base.OnItemsChanged(e);
        if (!_preserveKeysThroughItemsChange || _restoreScheduled)
            return;

        _restoreScheduled = true;
        Dispatcher.BeginInvoke(
            new Action(RestoreRememberedSelection),
            DispatcherPriority.ContextIdle);
    }

    private void RestoreRememberedSelection()
    {
        _restoreScheduled = false;
        _restoringSelection = true;
        try
        {
            if (SelectionKeyPath is null || _rememberedKeys.Count == 0)
                return;
            if (!IsLoaded || Items.Count == 0)
                return;

            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (SelectionMode == DataGridSelectionMode.Single)
            {
                object? match = null;
                foreach (var item in Items)
                {
                    var key = KeyFor(item);
                    if (key is { Length: > 0 } && _rememberedKeys.Contains(key))
                    {
                        match = item;
                        matched.Add(key);
                        break;
                    }
                }
                SelectedItem = match;
            }
            else
            {
                SelectedItems.Clear();
                foreach (var item in Items)
                {
                    var key = KeyFor(item);
                    if (key is { Length: > 0 } && _rememberedKeys.Contains(key))
                    {
                        SelectedItems.Add(item);
                        matched.Add(key);
                    }
                }
            }

            _rememberedKeys.Clear();
            foreach (var key in matched)
                _rememberedKeys.Add(key);

            if (matched.Count == 0)
                RowSelectionCheckBox.ClearAnchor(this);
            else if (SelectedItem is not null)
                RowSelectionCheckBox.SetAnchor(this, SelectedIndex);
        }
        finally
        {
            _restoringSelection = false;
            // A future user deselection must never be swallowed by a stale flag.
            _preserveKeysThroughItemsChange = false;
        }
    }

    public bool IsPreservingSelectionThroughItemsChange => _preserveKeysThroughItemsChange;
    public bool IsRestoringRememberedSelection => _restoringSelection;

    /// <summary>
    /// Clears both the live selection and every remembered key/anchor. Use this for
    /// explicit user deselection so a later refresh cannot resurrect the rows.
    /// </summary>
    public void ClearSelectionAndMemory()
    {
        _rememberedKeys.Clear();
        _preserveKeysThroughItemsChange = false;
        _restoreScheduled = false;
        RowSelectionCheckBox.ClearAnchor(this);
        UnselectAll();
    }

    private void ClearRememberedSelection()
    {
        _rememberedKeys.Clear();
        _preserveKeysThroughItemsChange = false;
        RowSelectionCheckBox.ClearAnchor(this);
    }

    private string? KeyFor(object? item)
    {
        if (item is null || SelectionKeyPath is not { Length: > 0 } path)
            return null;

        var property = item.GetType().GetProperty(
            path,
            BindingFlags.Public | BindingFlags.Instance);
        if (property is null)
            return null;

        return Convert.ToString(property.GetValue(item), CultureInfo.InvariantCulture);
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
        if (current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
            return System.Windows.Media.VisualTreeHelper.GetParent(current);
        return LogicalTreeHelper.GetParent(current)
            ?? (current is ContentElement content ? ContentOperations.GetParent(content) : null);
    }
}
