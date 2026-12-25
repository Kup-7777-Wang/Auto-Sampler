using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Autosampler.Presentation.Controls;

internal enum WorkbenchDialogTone { Normal, Primary, Danger }

public partial class WorkbenchDialog : Window
{
    internal WorkbenchDialog(Window owner, string title, string icon, double width, FrameworkElement body,
        double minBodyHeight = 90)
    {
        InitializeComponent();
        Owner = owner;
        Title = title;
        Width = width + 24;
        TitleLabel.Text = title;
        TitleIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, icon);
        Body.MinHeight = minBodyHeight;
        Body.Content = body;
    }

    private void DragTitle(object sender, MouseButtonEventArgs e)
    {
        if (!DialogCloseButton.IsMouseOver && e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    internal Button AddAction(string label, WorkbenchDialogTone tone = WorkbenchDialogTone.Normal,
        bool cancel = false)
    {
        var button = new Button
        {
            Content = label,
            IsCancel = cancel,
            Style = (Style)FindResource(tone switch
            {
                WorkbenchDialogTone.Primary => "DialogPrimary",
                WorkbenchDialogTone.Danger => "DialogDanger",
                _ => "DialogSecondary"
            })
        };
        if (Actions.Children.Count > 0 && Actions.Children[^1] is Button previous)
            previous.Margin = new Thickness(0, 0, 10, 0);
        Actions.Children.Add(button);
        return button;
    }

    internal bool? ShowWithShade(IInputElement initialFocus)
    {
        var owner = Owner;
        var previousFocus = Keyboard.FocusedElement;
        var shade = owner.FindName("ModalShade") as UIElement;
        var previousVisibility = shade?.Visibility;
        if (shade is not null)
            shade.Visibility = Visibility.Visible;
        ContentRendered += (_, _) => Keyboard.Focus(initialFocus);
        try
        {
            return ShowDialog();
        }
        finally
        {
            if (shade is not null && previousVisibility is { } visibility)
                shade.Visibility = visibility;
            if (previousFocus is UIElement { IsVisible: true, IsEnabled: true } element &&
                ReferenceEquals(GetWindow(element), owner))
                Keyboard.Focus(previousFocus);
        }
    }

    internal void Accept() => DialogResult = true;

    private void CloseDialog(object sender, RoutedEventArgs e) => Close();
}

internal enum ConfirmationResult { Cancel, Confirm, Discard, Save }

internal sealed record ConfirmationAction(ConfirmationResult Result, string Label, WorkbenchDialogTone Tone);

internal static class ConfirmationDialog
{
    public static ConfirmationResult Show(Window owner, string title, string message, string titleIcon,
        string bodyIcon, params ConfirmationAction[] actions)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)owner.FindResource("VectorStroke"),
            Width = 24,
            Height = 24,
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, bodyIcon);
        icon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty,
            bodyIcon == "IconWarning" ? "Warning" : "Teal");
        DockPanel.SetDock(icon, Dock.Left);
        var prompt = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var body = new DockPanel { Margin = new Thickness(0, 12, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        body.Children.Add(icon);
        body.Children.Add(prompt);
        var dialog = new WorkbenchDialog(owner, title, titleIcon, 400, body);
        Button? initial = null;
        var result = ConfirmationResult.Cancel;
        foreach (var action in actions)
        {
            var isCancel = action.Result == ConfirmationResult.Cancel;
            var button = dialog.AddAction(action.Label, action.Tone, isCancel);
            initial ??= button;
            if (isCancel)
                initial = button;
            else
            {
                button.Click += (_, _) =>
                {
                    result = action.Result;
                    dialog.Accept();
                };
            }
        }
        return initial is not null && dialog.ShowWithShade(initial) == true ? result : ConfirmationResult.Cancel;
    }
}
