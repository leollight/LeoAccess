using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using LeoAccess.Contracts.Devices;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using Microsoft.Win32;

namespace LeoAccess.Controller.Dialogs;

public partial class KeylogWindow : Window
{
    private readonly ControllerAdminViewModel _adminVm;
    private readonly Guid _deviceId;
    private readonly List<KeylogEntryDto> _all = new();
    private bool _loading;

    public KeylogWindow(ControllerAdminViewModel adminVm, Guid deviceId, string deviceName)
    {
        InitializeComponent();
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
        try
        {
            var entries = await _adminVm.GetKeystrokesAsync(_deviceId, limit: 2000);
            _all.Clear();
            _all.AddRange(entries);
            ApplyFilter();
            StatusText.Text = $"Loaded {_all.Count} captured line(s). Newest first.";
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
                (x.WindowTitle?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || x.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export captured keystrokes",
            FileName = $"leoaccess-keylog-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var builder = new StringBuilder();
            builder.AppendLine("Timestamp,Window,CapturedText");
            foreach (var entry in _all)
            {
                builder.Append('"').Append(entry.At.ToString("O")).Append("\",\"");
                builder.Append((entry.WindowTitle ?? string.Empty).Replace("\"", "\"\"")).Append("\",\"");
                builder.Append(entry.Text.Replace("\"", "\"\"")).AppendLine("\"");
            }

            File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"Exported {_all.Count} line(s) to {dialog.FileName}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }
}
