using System.Collections.Generic;
using System.Linq;
using System.Windows;
using LeoAccess.Contracts.Credits;

namespace LeoAccess.Controller.Dialogs;

public partial class FundingHistoryWindow : Window
{
    public FundingHistoryWindow(IEnumerable<HostCreditTransactionDto> transactions, int currentBalance)
    {
        InitializeComponent();
        var rows = transactions.ToList();
        FundingHistoryGrid.ItemsSource = rows;
        FundingHistoryEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FundingHistorySummaryText.Text = rows.Count == 0
            ? $"Current balance: \u264C {currentBalance} Leon"
            : $"Current balance: \u264C {currentBalance} Leon  ·  {rows.Count} transaction(s)";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
