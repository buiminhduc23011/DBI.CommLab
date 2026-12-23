using System.Windows;
using System.Windows.Controls;
using DBI.CommLab.Mqtt;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab;

public partial class MainWindow
{
    private readonly OutputBuffer _log = new();
    private readonly TextBlock _logLoss = Text("", "Muted", 12);
    private string _logKind = "Output";

    private void InitializeOutput()
    {
        _logLoss.Id("LogLoss");
        _logLoss.Margin = new Thickness(5, 0, 5, 0);
        LogTools.Children.Add(_logLoss);
        foreach (string kind in new[] { "Output", "Traffic", "Errors" })
            LogKinds.Children.Add(Action(kind, "Log:" + kind, () => { _logKind = kind; RefreshLog(); }));
        LogTools.Children.Add(Action("Copy", "CopyLog", () =>
        {
            try
            {
                if (LogRows.Items.Count > 0)
                    Clipboard.SetText(string.Join(Environment.NewLine, LogRows.Items.Cast<string>()));
            }
            catch (Exception ex) { Notify($"Cannot copy log. {ex.Message}", true); }
        }, "\uE8C8"));
        LogTools.Children.Add(Action("Hide output", "HideOutput", () => _actions["Output"].Execute(null), "\uE711", true));
        RefreshLog();
    }

    private bool VisibleInLog(string kind, string text) =>
        (_logKind == "Output" || _logKind == "Traffic" && kind == "Traffic" || _logKind == "Errors" && kind == "Error")
        && text.Contains(LogFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase);

    private void Log(string kind, string message)
    {
        var text = $"{DateTime.Now:HH:mm:ss.fff}   {kind,-10}  {message.ReplaceLineEndings(" ")}";
        long previous = _log.Dropped;
        text = _log.Add(kind, text, (oldKind, oldLine) =>
        {
            if (VisibleInLog(oldKind, oldLine)) LogRows.Items.RemoveAt(0);
        });
        if (_log.Dropped != previous) _logLoss.Text = $"{_log.Dropped:N0} older lines removed";
        if (VisibleInLog(kind, text)) LogRows.Items.Add(text);
    }

    private void FilterChanged(object sender, TextChangedEventArgs args)
    {
        if (LogRows != null) RefreshLog();
    }

    private void RefreshLog()
    {
        foreach (Button button in LogKinds.Children)
            button.SetResourceReference(BackgroundProperty, (string)button.Content == _logKind ? "Tint" : "Rail");
        LogRows.Items.Clear();
        foreach (var (kind, text) in _log.Lines)
            if (VisibleInLog(kind, text)) LogRows.Items.Add(text);
    }
}
