using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace LeoAccess.Controller.Controls;

/// <summary>
/// DataGrid with a scoped TextBlock style so every generated cell value is centred under its
/// heading and wraps instead of forcing horizontal scrolling. Only this grid's cells are affected.
/// </summary>
public sealed class CenteredDataGrid : DataGrid
{
    public CenteredDataGrid()
    {
        var textStyle = new Style(typeof(TextBlock));
        textStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
        textStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        textStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        textStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(1)));
        Resources[typeof(TextBlock)] = textStyle;
    }
}
