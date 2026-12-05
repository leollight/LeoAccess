using System.Windows;

namespace LeoAccess.Controller.Dialogs;

public partial class TextPromptDialog : Window
{
    private readonly int? _minimum;
    private readonly int? _maximum;

    public TextPromptDialog(
        string title,
        string detail,
        string label,
        string defaultValue = "",
        int? minimum = null,
        int? maximum = null)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        DetailText.Text = detail;
        LabelText.Text = label;
        ValueBox.Text = defaultValue;
        _minimum = minimum;
        _maximum = maximum;
        Loaded += (_, _) => { ValueBox.Focus(); ValueBox.SelectAll(); };
    }

    public string Value { get; private set; } = string.Empty;

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        var value = ValueBox.Text.Trim();
        if (value.Length == 0)
        {
            ErrorText.Text = "A value is required.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        if (_minimum.HasValue || _maximum.HasValue)
        {
            if (!int.TryParse(value, out var number))
            {
                ErrorText.Text = "Enter a whole number.";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            if ((_minimum.HasValue && number < _minimum.Value) || (_maximum.HasValue && number > _maximum.Value))
            {
                ErrorText.Text = $"Enter a value between {_minimum ?? int.MinValue} and {_maximum ?? int.MaxValue}.";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
        }

        Value = value;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
