using System.Windows;
using System.Windows.Controls;

namespace LeoAccess.Controller.Controls;

/// <summary>
/// Text column whose generated cell text is centred and wrapped beneath its heading. This
/// guarantees alignment independently of the grid's implicit TextBlock resources.
/// </summary>
public sealed class CenteredTextColumn : DataGridTextColumn
{
    public CenteredTextColumn()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(1)));
        ElementStyle = style;
    }
}
