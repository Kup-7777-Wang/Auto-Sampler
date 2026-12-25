using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Autosampler.Presentation.Controls;

public partial class InsertRowsDialog : UserControl
{
    private const int DefaultCount = 5;
    private Button? _confirm;

    private InsertRowsDialog() => InitializeComponent();

    internal static int Prompt(Window owner)
    {
        var input = new InsertRowsDialog();
        var dialog = new WorkbenchDialog(owner, "插入多行", "IconTableAdd", 380, input, minBodyHeight: 80);
        dialog.AddAction("取消", cancel: true).Width = 80;
        var confirm = dialog.AddAction("确定", WorkbenchDialogTone.Primary);
        confirm.Width = 80;
        confirm.IsDefault = true;
        input._confirm = confirm;
        input.NumberInput.Text = DefaultCount.ToString(CultureInfo.CurrentCulture);
        input.NumberInput.SelectAll();
        input.ValidateInput();

        var count = 0;
        confirm.Click += (_, _) =>
        {
            if (!TryReadCount(input.NumberInput.Text, out count) || dialog.DialogResult == true)
                return;
            dialog.Accept();
        };
        return dialog.ShowWithShade(input.NumberInput) == true ? count : 0;
    }

    private void InputChanged(object sender, TextChangedEventArgs e) => ValidateInput();

    private void InputKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
            case Key.Down:
                ChangeCount(e.Key == Key.Up ? 1 : -1);
                e.Handled = true;
                break;
            case Key.Enter when !TryReadCount(NumberInput.Text, out _):
                ValidateInput(showEmptyError: true);
                e.Handled = true;
                break;
        }
    }

    private void StepUp(object sender, RoutedEventArgs e) => ChangeCount(1);
    private void StepDown(object sender, RoutedEventArgs e) => ChangeCount(-1);

    private void ChangeCount(int step)
    {
        var next = TryReadCount(NumberInput.Text, out var current)
            ? Math.Clamp((long)current + step, 1, int.MaxValue)
            : 1;
        NumberInput.Text = next.ToString(CultureInfo.CurrentCulture);
        NumberInput.Focus();
        NumberInput.SelectAll();
    }

    private void ValidateInput(bool showEmptyError = false)
    {
        if (_confirm is null)
            return;

        var valid = TryReadCount(NumberInput.Text, out var value);
        var showError = !valid && (showEmptyError || !string.IsNullOrWhiteSpace(NumberInput.Text));
        _confirm.IsEnabled = valid;
        StepUpButton.IsEnabled = !valid || value < int.MaxValue;
        StepDownButton.IsEnabled = !valid || value > 1;
        NumericEntry.Tag = showError;
        InputError.Text = showError ? ErrorMessage(NumberInput.Text) : "";
        InputError.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool TryReadCount(string text, out int count) => int.TryParse(text, out count) && count > 0;

    private static string ErrorMessage(string text)
    {
        var digits = text.Trim();
        var sign = CultureInfo.CurrentCulture.NumberFormat.PositiveSign;
        if (sign.Length > 0 && digits.StartsWith(sign, StringComparison.Ordinal))
            digits = digits[sign.Length..];
        return digits.Length > 0 && digits.All(char.IsAsciiDigit) && !int.TryParse(text, out _)
            ? "插入行数超出允许范围"
            : "请输入有效的正整数";
    }
}
