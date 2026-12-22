using System.Windows;

namespace LeoAccess.Controller.Dialogs;

public partial class LeonQueryPopupWindow : Window
{
    public LeonQueryPopupWindow(string detail)
    {
        InitializeComponent();
        DetailText.Text = detail;
    }
}
