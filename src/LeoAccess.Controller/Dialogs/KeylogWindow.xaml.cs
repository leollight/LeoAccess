using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeoAccess.Contracts.Devices;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using Microsoft.Win32;

namespace LeoAccess.Controller.Dialogs;

public partial class KeylogWindow : Window
{
    private readonly ControllerAdminViewModel _adminVm;
    private readonly Guid _deviceId;
    private readonly List<LoginActivityRow> _all = new();
    private readonly List<LoginActivityRow> _contextMenuRows = new();
    private bool _loading;

    public KeylogWindow(ControllerAdminViewModel adminVm, Guid deviceId, string deviceName)
    {
        InitializeComponent();
        try
        {
            var config = new Services.ControllerConfigStore().Load();
            Services.ThemeManager.ApplyTheme(
                Services.ThemeManager.ParseTheme(config.Theme),
                Resources);
        }
        catch
        {
            // Keep the merged light theme if the per-user config is unavailable.
        }
        _adminVm = adminVm;
        _deviceId = deviceId;
        DeviceNameText.Text = $"{deviceName} · {deviceId}";
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_loading)
            return;

        _loading = true;
        RefreshButton.IsEnabled = false;
        ExportButton.IsEnabled = false;
        DeleteSelectedButton.IsEnabled = false;
        try
        {
            var entries = await _adminVm.GetKeystrokesAsync(_deviceId, limit: 2000);
            _all.Clear();
            _all.AddRange(entries.Select(LoginActivityRow.TryCreate).Where(row => row is not null).Select(row => row!));
            ApplyFilter();
            StatusText.Text = $"Loaded {_all.Count} key-log record(s). Newest first.";
        }
        catch (Exception ex)
        {
            StatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
            ExportButton.IsEnabled = _all.Count > 0;
        }
    }

    private void ApplyFilter()
    {
        var term = FilterBox.Text.Trim();
        KeylogGrid.ItemsSource = string.IsNullOrWhiteSpace(term)
            ? _all
            : _all.Where(x =>
                x.Host.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Window.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Username.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Password.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void KeylogGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DeleteSelectedButton.IsEnabled = KeylogGrid.SelectedItems.Count > 0;
        StatusText.Text = KeylogGrid.SelectedItems.Count == 0
            ? $"Loaded {_all.Count} key-log record(s). Newest first."
            : $"{KeylogGrid.SelectedItems.Count} key-log record(s) selected.";
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;
        if (FindVisualParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null
            || FindVisualParent<TextBox>(source) is not null)
        {
            return;
        }
        if (FindVisualParent<DataGridRow>(source) is null)
            KeylogGrid.UnselectAll();
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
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
        return System.Windows.LogicalTreeHelper.GetParent(current)
            ?? (current is System.Windows.ContentElement content ? System.Windows.ContentOperations.GetParent(content) : null);
    }

    private void KeylogGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = ItemsControl.ContainerFromElement(KeylogGrid, e.OriginalSource as DependencyObject) as DataGridRow;
        if (row is null)
        {
            KeylogGrid.UnselectAll();
            _contextMenuRows.Clear();
            return;
        }
        if (!row.IsSelected)
        {
            KeylogGrid.SelectedItems.Clear();
            row.IsSelected = true;
            KeylogGrid.CurrentItem = row.Item;
        }
    }

    private void KeylogGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        _contextMenuRows.Clear();
        _contextMenuRows.AddRange(KeylogGrid.SelectedItems.OfType<LoginActivityRow>());
        if (_contextMenuRows.Count == 0)
            e.Handled = true;
    }

    private void CopyUsernameMenuItem_Click(object sender, RoutedEventArgs e) =>
        CopySelected(row => row.Username, "username / email");

    private void CopyPasswordMenuItem_Click(object sender, RoutedEventArgs e) =>
        CopySelected(row => row.Password, "password");

    private void CopySelected(Func<LoginActivityRow, string> selector, string label)
    {
        var selected = _contextMenuRows.Count > 0
            ? _contextMenuRows
            : KeylogGrid.SelectedItems.OfType<LoginActivityRow>().ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = "Select a key-log record first.";
            return;
        }

        var values = selected
            .Select(selector)
            .Where(value => !string.IsNullOrEmpty(value))
            .ToList();
        if (values.Count == 0)
        {
            StatusText.Text = $"The selected record has no captured {label}.";
            return;
        }

        if (ClipboardCopy.TrySetText(string.Join(Environment.NewLine, values), out var error))
        {
            StatusText.Text = values.Count == 1
                ? $"Copied {label} to the clipboard."
                : $"Copied {label}s for {values.Count} records to the clipboard.";
        }
        else
        {
            StatusText.Text = $"Clipboard copy failed: {error}";
        }
    }

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = KeylogGrid.SelectedItems
            .OfType<LoginActivityRow>()
            .Where(row => row.Id != Guid.Empty)
            .ToList();
        if (selected.Count == 0)
            return;

        var preview = string.Join("\n", selected.Take(8).Select(row => $"{row.Date} {row.Time} - {row.Host} - {row.Window} - {row.Username}"));
        if (selected.Count > 8)
            preview += $"\n… and {selected.Count - 8} more.";

        if (!ConfirmDeleteDialog.Show(
                this,
                "Delete Key-Log Records",
                $"Permanently delete {selected.Count} selected login record(s)? This cannot be undone.",
                preview))
        {
            return;
        }

        try
        {
            DeleteSelectedButton.IsEnabled = false;
            var deleted = await _adminVm.DeleteLoginEventsAsync(_deviceId, selected.Select(row => row.Id).ToList());
            StatusText.Text = $"Permanently deleted {deleted} key-log record(s).";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Delete failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
            DeleteSelectedButton.IsEnabled = KeylogGrid.SelectedItems.Count > 0;
        }
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export key-log records",
            FileName = $"leoaccess-key-log-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var builder = new StringBuilder();
            builder.AppendLine("Host,Date,Time,WindowOrAppOrSite,UsernameOrEmail,Password");
            foreach (var entry in _all)
            {
                builder.Append('"').Append(entry.Host.Replace("\"", "\"\"")).Append("\",\"");
                builder.Append(entry.Date).Append("\",\"");
                builder.Append(entry.Time).Append("\",\"");
                builder.Append(entry.Window.Replace("\"", "\"\"")).Append("\",\"");
                builder.Append(entry.Username.Replace("\"", "\"\"")).Append("\",\"");
                builder.Append(entry.Password.Replace("\"", "\"\"")).AppendLine("\"");
            }

            File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"Exported {_all.Count} key-log record(s) to {dialog.FileName}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }
}
