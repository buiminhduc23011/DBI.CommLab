using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab.UI;

// All modal edits have distinct accept and cancel paths. Closing and Escape never accept.
internal sealed class Dialog : Window
{
    public StackPanel Fields { get; } = new();
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBlock _error = Text("", "Error");
    public string Choice { get; private set; } = "Cancel";
    public Func<string?>? Validate { get; set; }

    public Dialog(Window owner, string title, string message, string accept, string? secondary = null,
        bool enterAccepts = false, double width = 442)
    {
        Owner = owner;
        Title = title;
        Style = Controls.Style("ShellWindow");
        Width = width;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.Id("Modal");
        var body = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        var info = Text(message, "Ink", 14);
        info.Id("DialogMessage");
        info.TextWrapping = TextWrapping.Wrap;
        info.Margin = new Thickness(0, 0, 0, 10);
        var contents = new StackPanel();
        contents.Children.Add(info);
        contents.Children.Add(Fields);
        BodyButton(accept, "Accept", enterAccepts);
        if (secondary != null) BodyButton(secondary, "Discard");
        BodyButton("Cancel", "Cancel", !enterAccepts);
        DockPanel.SetDock(_actions, Dock.Bottom);
        body.Children.Add(_actions);
        _error.Id("DialogError");
        _error.TextWrapping = TextWrapping.Wrap;
        _error.Visibility = Visibility.Collapsed;
        contents.Children.Add(_error);
        body.Children.Add(new ScrollViewer { Content = contents, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = body;
    }

    private void BodyButton(string text, string id, bool primary = false)
    {
        var button = new Button { Content = text, IsDefault = primary, IsCancel = id == "Cancel",
            MinWidth = 82, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(12, 5, 12, 5) }.Id(id);
        if (id != "Cancel")
            button.Click += (_, _) =>
            {
                if (id == "Accept" && Validate?.Invoke() is string message)
                {
                    _error.Text = message;
                    _error.Visibility = Visibility.Visible;
                    _error.BringIntoView();
                    return;
                }
                Choice = id;
                DialogResult = true;
            };
        _actions.Children.Add(button);
    }

    public T Field<T>(string caption, string id, T input) where T : Control
    {
        var label = Text(caption, "Muted", 12);
        label.Margin = new Thickness(0, 4, 0, 3);
        Fields.Children.Add(label);
        input.Id(id, caption);
        input.Margin = new Thickness(0, 0, 0, 6);
        Fields.Children.Add(input);
        return input;
    }

    public TextBox Input(string caption, string id, string value = "", bool focus = false)
    {
        var field = Field(caption, id, new TextBox { Text = value, MinHeight = 30 });
        if (focus) Loaded += (_, _) => { Keyboard.Focus(field); field.SelectAll(); };
        return field;
    }

    public static string? Prompt(Window window, string title, string message, string initial)
    {
        var dialog = new Dialog(window, title, message, "Apply", enterAccepts: true);
        var text = dialog.Input("Name", "DialogInput", initial, true);
        dialog.Validate = () => string.IsNullOrWhiteSpace(text.Text) ? "Enter a name." : null;
        return dialog.ShowDialog() == true ? text.Text.Trim() : null;
    }

    public static bool Confirm(Window window, string title, string message, string accept) =>
        new Dialog(window, title, message, accept).ShowDialog() == true;
}
