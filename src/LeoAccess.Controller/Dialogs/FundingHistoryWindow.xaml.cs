using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeoAccess.Contracts.Credits;

namespace LeoAccess.Controller.Dialogs;

public partial class FundingHistoryWindow : Window
{
    private readonly List<HostCreditTransactionDto> _credits = [];
    private readonly List<HostCreditTransactionDto> _debits = [];

    public FundingHistoryWindow(IEnumerable<HostCreditTransactionDto> transactions, int currentBalance)
    {
        InitializeComponent();
        var rows = transactions.ToList();
        _credits = rows.Where(t => t.Delta > 0).ToList();
        _debits = rows.Where(t => t.Delta < 0).ToList();
        CreditsGrid.ItemsSource = _credits;
        DebitsGrid.ItemsSource = _debits;
        CreditsEmptyText.Visibility = _credits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DebitsEmptyText.Visibility = _debits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FundingHistorySummaryText.Text = $"Leon History  \u00B7  Balance \u264C {currentBalance} Leon";
    }

    private void CopyCreditsButton_Click(object sender, RoutedEventArgs e) =>
        CopyTransactions(CreditsGrid, _credits, "Credits");

    private void CopyDebitsButton_Click(object sender, RoutedEventArgs e) =>
        CopyTransactions(DebitsGrid, _debits, "Debits");

    private void CopyTransactions(
        DataGrid grid,
        IReadOnlyList<HostCreditTransactionDto> allRows,
        string sheetName)
    {
        var selected = grid.SelectedItems.OfType<HostCreditTransactionDto>().ToList();
        var rows = (selected.Count > 0 ? selected : allRows)
            .OrderByDescending(t => t.CreatedAt)
            .ToList();
        if (rows.Count == 0)
            return;

        string[] headers =
            ["Time", "Type", "Amount", "Balance", "Host", "Admin", "Reference", "Status"];
        var text = Services.PlainTextTableFormatter.Format(
            headers,
            rows.Select(row => (IReadOnlyList<string>)
            [
                Services.DisplayTime.Format(row.CreatedAt),
                row.Delta > 0 ? "CREDIT" : "DEBIT",
                row.AmountDisplay,
                row.BalanceDisplay,
                row.HostDisplay,
                row.AdminNameDisplay,
                row.ReferenceDisplay,
                row.StatusDisplay
            ]));

        try
        {
            Clipboard.SetText(text);
            Title = $"Leon History - {rows.Count} {sheetName.ToLowerInvariant()} row(s) copied";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Clipboard contention is transient; the previous title is harmless.
        }
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;

        if (FindVisualParent<DataGridRow>(source) is { } creditsRow && IsWithin(creditsRow, CreditsGrid))
        {
            DebitsGrid.UnselectAll();
            return;
        }
        if (FindVisualParent<DataGridRow>(source) is { } debitsRow && IsWithin(debitsRow, DebitsGrid))
        {
            CreditsGrid.UnselectAll();
            return;
        }
        var header = FindVisualParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(source);
        var button = FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source);
        if (header is not null
            || FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(source) is not null
            || (button is not null && button is not System.Windows.Controls.Primitives.DataGridColumnHeader)
            || FindVisualParent<TextBox>(source) is not null)
        {
            return;
        }

        CreditsGrid.UnselectAll();
        DebitsGrid.UnselectAll();
        QueryPopup.IsOpen = false;
    }

    private static bool IsWithin(DependencyObject child, DependencyObject ancestor)
    {
        for (var current = child; current is not null; current = GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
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

    private void QueryDisplay_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBlock { Tag: HostCreditTransactionDto row })
            return;
        QueryPopupText.Text =
            $"Host: {row.HostDisplay}\n" +
            $"Amount: {row.AmountDisplay}\n" +
            $"Balance after: {row.BalanceDisplay}\n" +
            $"Reference: {row.ReferenceDisplay}\n" +
            $"Date: {LeoAccess.Controller.Services.DisplayTime.Format(row.CreatedAt)}";
        QueryPopup.PlacementTarget = sender as UIElement;
        QueryPopup.IsOpen = true;
    }
}
