using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LeoAccess.Controller.Dialogs;

/// <summary>
/// Explicit destructive confirmation with Cancel and Delete Permanently actions. Used by file and
/// login-event deletion so the action name is unambiguous and the dialog is owned by the active
/// Leo Access window (never hidden behind the floating viewer).
/// </summary>
public sealed class ConfirmDeleteDialog : Window
{
    private ConfirmDeleteDialog(string title, string message, string itemDescription)
    {
        Title = title;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brushes.White;

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var messageText = new TextBlock
        {
            Text = message,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        var itemText = new TextBlock
        {
            Text = itemDescription,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        };

        var cancel = new Button
        {
            Content = "Cancel",
            MinWidth = 90,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        cancel.Click += (_, _) =>
        {
            DialogResult = false;
            Close();
        };

        var delete = new Button
        {
            Content = "Delete Permanently",
            MinWidth = 150,
            Padding = new Thickness(14, 6, 14, 6),
            Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold
        };
        delete.Click += (_, _) =>
        {
            DialogResult = true;
            Close();
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        actions.Children.Add(cancel);
        actions.Children.Add(delete);

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(titleText);
        panel.Children.Add(messageText);
        panel.Children.Add(itemText);
        panel.Children.Add(actions);
        Content = panel;
    }

    public static bool Show(Window? owner, string title, string message, string itemDescription)
    {
        var dialog = new ConfirmDeleteDialog(title, message, itemDescription);
        if (owner is { IsLoaded: true })
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }
}
