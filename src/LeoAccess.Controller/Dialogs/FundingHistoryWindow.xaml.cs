using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeoAccess.Contracts.Credits;

namespace LeoAccess.Controller.Dialogs;

public partial class FundingHistoryWindow : Window
{
    public FundingHistoryWindow(IEnumerable<HostCreditTransactionDto> transactions, int currentBalance)
    {
        InitializeComponent();
        var rows = transactions.ToList();
        var credits = rows.Where(t => t.Delta > 0).ToList();
        var debits = rows.Where(t => t.Delta < 0).ToList();
        CreditsGrid.ItemsSource = credits;
        DebitsGrid.ItemsSource = debits;
        CreditsEmptyText.Visibility = credits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DebitsEmptyText.Visibility = debits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FundingHistorySummaryText.Text = $"Leon History  \u00B7  Balance \u264C {currentBalance} Leon";

        // A real selectable text surface, separate from the DataGrids, so transaction
        // details can be highlighted with the mouse and copied with Ctrl+C.
        FundingHistorySelectableText.Text = string.Join(Environment.NewLine,
            rows.OrderByDescending(t => t.CreatedAt)
                .Select(t => string.Join(" | ",
                    Services.DisplayTime.Format(t.CreatedAt),
                    t.Delta > 0 ? "CREDIT" : "DEBIT",
                    $"Amount {t.AmountDisplay}",
                    $"Balance {t.BalanceDisplay}",
                    $"Host {t.HostDisplay}",
                    $"Admin {t.AdminNameDisplay}",
                    $"Reference {t.ReferenceDisplay}")));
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
        e.Handled = true;
    }
}
