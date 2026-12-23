using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DBI.CommLab.UI;

internal static class Controls
{
    public static void Theme(bool dark)
    {
        var app = Application.Current;
        var styles = app.Resources.MergedDictionaries;
        var uri = new Uri($"pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.{(dark ? "Dark" : "Light")}.xaml");
        if (styles.Count == 0) styles.Add(new ResourceDictionary { Source = uri });
        else if (styles[0].Source != uri) styles[0] = new ResourceDictionary { Source = uri };
        foreach (var (name, light, night) in new (string,string,string)[]
        {
            ("Canvas", "#F3F6FA", "#171D26"), ("Panel", "#FFFFFF", "#202832"),
            ("Rail", "#F7F9FC", "#1B222C"), ("Rule", "#DDE3EB", "#354151"),
            ("Ink", "#1D2B3C", "#EEF3FA"), ("Muted", "#526580", "#AABBD0"),
            ("Accent", "#105EB7", "#82BCFF"), ("Tint", "#DCEBFE", "#213F63"),
            ("Hover", "#E8EEF6", "#2A3646"), ("Positive", "#08735B", "#54DAB8"),
            ("Error", "#B82F35", "#FF9898"), ("Warning", "#8B5400", "#FFD591"),
            ("Status", "#17395F", "#10253E"), ("StatusInk", "#F0F7FF", "#E3F1FF")
        })
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            app.Resources[name] = brush;
        }
    }

    public static T Id<T>(this T control, string id, string? name = null) where T : FrameworkElement
    {
        AutomationProperties.SetAutomationId(control, id);
        if (name != null) AutomationProperties.SetName(control, name);
        return control;
    }

    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    public static TextBlock Glyph(string icon, int size = 14)
    {
        var glyph = new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        return glyph;
    }

    public static Button Tool(string label, string id, string? icon = null, bool iconOnly = false)
    {
        var button = new Button { Style = Style("Tool"), ToolTip = label }.Id(id, label);
        if (icon == null) button.Content = label;
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Glyph(icon));
            if (!iconOnly) row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(7, 0, 0, 0) });
            button.Content = row;
        }
        return button;
    }

    public static Button Action(string label, string id, Action click, string? icon = null, bool compact = false)
    {
        var button = Tool(label, id, icon, compact);
        button.Click += (_, _) => click();
        return button;
    }

    public static TextBlock Text(string text, string brush = "Ink", int size = 13)
    {
        var b = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center,
            FontSize = size, FontStyle = FontStyles.Normal, FontFamily = new FontFamily("Segoe UI"),
            TextTrimming = TextTrimming.CharacterEllipsis };
        b.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return b;
    }
}

internal sealed class ShellAction(string label, string icon, Action execute, Func<bool>? enabled = null) : ICommand
{
    public string Label => label;
    public string Icon => icon;
    public bool CanExecute(object? parameter) => enabled?.Invoke() ?? true;
    public void Execute(object? parameter) { if (CanExecute(parameter)) execute(); }
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}
