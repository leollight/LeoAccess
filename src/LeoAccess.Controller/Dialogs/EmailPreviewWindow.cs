using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LeoAccess.Controller.Dialogs;

/// <summary>
/// Lightweight, script-free visual preview of the rendered notification HTML.
/// Uses the built-in WPF browser surface so administrators can verify the design
/// without leaving the dashboard or opening an external website.
/// </summary>
public sealed class EmailPreviewWindow : Window
{
    public EmailPreviewWindow(string templateName, string subject, string htmlBody)
    {
        Title = $"Email Preview — {templateName}";
        Width = 820;
        Height = 760;
        MinWidth = 560;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EEF3FB"));

        var header = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#081A3A")),
            Padding = new Thickness(18, 12, 18, 12)
        };
        header.Child = new StackPanel
        {
            Children =
            {
                new TextBlock
                {
                    Text = templateName,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#35D6FF"))
                },
                new TextBlock
                {
                    Text = subject,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0)
                }
            }
        };

        var browser = new WebBrowser
        {
            Margin = new Thickness(12)
        };
        var previewPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-EmailPreview-{Guid.NewGuid():N}.html");
        try
        {
            File.WriteAllText(previewPath, htmlBody, new UTF8Encoding(false));
            browser.Navigate(new Uri(previewPath));
            Closed += (_, _) =>
            {
                try { File.Delete(previewPath); } catch { }
            };
        }
        catch
        {
            browser.NavigateToString(htmlBody);
        }

        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(browser);
        Content = dock;
    }
}
