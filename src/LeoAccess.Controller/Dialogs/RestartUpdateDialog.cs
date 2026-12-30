using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LeoAccess.Controller.Dialogs;

/// <summary>Modal prompt shown after an update payload is downloaded and staged.</summary>
public sealed class RestartUpdateDialog : Window
{
    private RestartUpdateDialog(string version)
    {
        Title = "Restart Required";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brushes.White;

        var title = new TextBlock
        {
            Text = "Update ready to install",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var message = new TextBlock
        {
            Text = $"Version {version} has been downloaded. Leo Access must restart to apply it. "
                + "Your current session will close; open Leo Access again after the restart.",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18)
        };

        var cancel = new Button
        {
            Content = "Later",
            MinWidth = 90,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };

        var restart = new Button
        {
            Content = "Restart Now",
            MinWidth = 130,
            Padding = new Thickness(14, 6, 14, 6),
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x63, 0xED)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold
        };
        restart.Click += (_, _) => { DialogResult = true; Close(); };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        actions.Children.Add(cancel);
        actions.Children.Add(restart);

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(title);
        panel.Children.Add(message);
        panel.Children.Add(actions);
        Content = panel;
    }

    public static bool Show(Window? owner, string version)
    {
        var dialog = new RestartUpdateDialog(version);
        if (owner is { IsLoaded: true })
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }
}
