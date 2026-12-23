using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using DBI.CommLab.Models;
using DBI.CommLab.Storage;
using DBI.CommLab.UI;
using DBI.CommLab.Workspace;
using Microsoft.Win32;
using static DBI.CommLab.UI.Controls;
using static DBI.CommLab.Workspace.EditDecision;

namespace DBI.CommLab;

public partial class MainWindow : Window
{
    private readonly Runtime.PlcMonitor _plc = new();
    private readonly WorkspaceStore _store = new(WorkspaceStore.DefaultRoot());
    private WorkspaceSession? _session;
    private WorkspaceDocument? _document => _session?.Document;
    private WorkspaceLayout Layout => _session!.Layout;
    private bool _closed, _storageBusy, _initializing = true, _closeRequested;
    private readonly DispatcherTimer _layoutSave = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Dictionary<string, ShellAction> _actions = new();
    private static string ProductVersion => typeof(App).Assembly.GetName().Version!.ToString(3);

    public MainWindow()
    {
        Theme(false);
        InitializeComponent();
        Version.Text = "v" + ProductVersion;
        BuildActions();
        InitializeOutput();
        InitializePlc();
        InitializeBrokers();
        _layoutSave.Tick += (_, _) => FlushLayout();
        PreviewKeyDown += HandleShortcut;
        Closing += BeforeClose;
        Viewport.SizeChanged += (_, _) => { if (_session != null) FitPanels(); };
        IsEnabled = false;
        Loaded += async (_, _) =>
        {
            await ReloadWorkspaceAsync();
            _initializing = false;
            if (_closeRequested) Close();
            else IsEnabled = true;
        };
    }

    private async void BeforeClose(object? sender, CancelEventArgs args)
    {
        if (_closed) return;
        args.Cancel = true;
        if (_initializing) { _closeRequested = true; return; }
        if ((!IsEnabled && !_closeRequested) || _storageBusy || _session?.Changing == true || !FinishEditing()) return;
        _closeRequested = false;
        if (_session?.Dirty == true)
        {
            var decision = Decide();
            if (decision == Cancel || decision == Save && !await SaveDataAsync()) return;
            // PersistLayout uses the pre-edit tab snapshot until a successful document save.
            if (decision == Discard) _session.MarkLayoutChanged();
        }
        if (!FlushLayout() && !Dialog.Confirm(this, "Layout not saved",
                "The last saved layout will be kept. Close anyway?\n\n" + StorageInfo.Text, "Close anyway")) return;
        IsEnabled = false;
        await System.Windows.Threading.Dispatcher.Yield();
        _poll.Stop();
        _brokerPoll.Stop();
        _plc.Updated -= RefreshPlc;
        try { await Task.WhenAll(_plc.DisposeAsync().AsTask(), _mqtt.DisposeAsync().AsTask()); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Session disconnect error"); }
        _closed = true;
        Close();
    }

    private async Task ReloadWorkspaceAsync()
    {
        if (!FlushLayout()) return;
        _layoutSave.Stop();
        _views.Clear();
        Notice.Visibility = Visibility.Collapsed;
        try
        {
            _session = await Task.Run(() => new WorkspaceSession(_store));
            await ReconcileBrokers();
            ApplyTheme();
            if (_session.Warning != null) Notify(_session.Warning, true);
            Render();
            Log("Workspace", $"Opened offline · {_document!.Profiles.Count} PLC profiles · {_document.Brokers.Count} MQTT brokers.");
        }
        catch (Exception error)
        {
            _session = null;
            Panes.Children.Clear();
            ExplorerItems.Children.Clear();
            Notify($"Cannot open workspace. Use File → Recover previous save or Recover import backup. {error.Message}", true);
        }
        RecoverImport.IsEnabled = RecoverPrevious.IsEnabled = _session == null;
        CommandManager.InvalidateRequerySuggested();
    }

    private void ApplyTheme()
    {
        Theme(Layout.Dark);
        var button = ViewTools.Children.OfType<Button>().Single(b => b.Command == _actions["Theme"]);
        var name = Layout.Dark ? "Switch to light theme" : "Switch to dark theme";
        button.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(button, name);
    }

    private void LayoutChanged()
    {
        if (_session is null || _session.LayoutDamaged) return;
        _session.MarkLayoutChanged();
        _layoutSave.Stop();
        _layoutSave.Start();
    }

    private bool FlushLayout()
    {
        _layoutSave.Stop();
        if (_session?.LayoutPending != true) return true;
        try { _session.PersistLayout(); return true; }
        catch (Exception ex)
        {
            Notify($"Layout was not saved. Check the file and retry Save. {ex.Message}", true);
            RefreshCommands();
            return false;
        }
    }

    private void Notify(string text, bool error = false)
    {
        StorageInfo.Text = text;
        StorageInfo.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Ink");
        Notice.Visibility = Visibility.Visible;
        Log(error ? "Error" : "Workspace", text);
    }

    private void DismissClick(object sender, RoutedEventArgs e) => Notice.Visibility = Visibility.Collapsed;

    private void BuildActions()
    {
        void Register(string id, string label, string icon, Action action, Func<bool>? enabled = null) =>
            _actions[id] = new(label, icon, () =>
            {
                try { if (id == "Stop" || FinishEditing()) action(); }
                catch (Exception ex) { Notify(ex.Message, true); }
            }, () => _session != null && !_storageBusy && !_session.Changing && (enabled?.Invoke() ?? true));

        Register("NewProfile", "New PLC", "\uE710", NewProfile);
        Register("NewBroker", "New broker", "\uE710", () => ConfigureBroker(null));
        Register("BrokerSettings", "Broker settings", "\uE713", () => ConfigureBroker(CurrentBroker), CanEditBroker);
        Register("DeleteBroker", "Delete broker…", "\uE74D", DeleteBroker, CanEditBroker);
        Register("PlcSettings", "PLC settings", "\uE713", EditProfile, () => _session?.ActiveProfile != null && PlcOffline);
        Register("DeleteProfile", "Delete PLC…", "\uE74D", DeleteProfile, () => _session?.ActiveProfile != null && PlcOffline);
        Register("Start", "Start", "\uE768", StartPlc, () => _session?.ActiveProfile is { } p &&
            PlcOffline && (Layout.Active == null || OwnerOf(Layout.Active) == p));
        Register("Stop", "Stop", "\uE71A", StopPlc,
            () => _plc.State is Runtime.PlcState.Connecting or Runtime.PlcState.Connected);
        Register("NewTable", "New table", "\uE8A5", NewTable, () => _session?.ActiveProfile != null);
        Register("Save", "Save", "\uE74E", async () => await SaveDataAsync(),
            () => _session!.Dirty || _document!.Revision != null || _session.LayoutPending);
        Register("RenameTable", "Rename table…", "\uE8AC", RenameTable, () => CurrentTable != null);
        Register("DeleteTable", "Delete table…", "\uE74D", DeleteTable, () => CurrentTable != null);
        Register("Explorer", "Explorer", "\uE8B7", () => { Layout.ShowExplorer = !Layout.ShowExplorer; FitPanels(); LayoutChanged(); });
        Register("Output", "Output", "\uE756", () => { Layout.ShowOutput = !Layout.ShowOutput; FitPanels(); LayoutChanged(); });
        Register("Theme", "Switch theme", "\uE706", () => { Layout.Dark = !Layout.Dark; ApplyTheme(); LayoutChanged(); });
        Register("Reset", "Reset layout", "\uE777", () =>
        {
            _session!.ResetLayout();
            _views.Clear();
            Notice.Visibility = Visibility.Collapsed;
            Render();
            Log("Workspace", "Reset layout.");
        });
        Register("SplitRight", "Split right", "\uE89F", () => Change(() => Layout.Split(Division.Right)), () => Layout.All.Count() > 1);
        Register("SplitBelow", "Split below", "\uE74B", () => Change(() => Layout.Split(Division.Below)), () => Layout.All.Count() > 1);
        Register("Merge", "Join groups", "\uE8A1", () => Change(Layout.Merge), () => Layout.IsSplit);
        Register("Other", "Move to other group", "\uE8AB", () => Change(Layout.MoveToOtherGroup), () => Layout.IsSplit);
        Register("Earlier", "Move tab left", "\uE72B", () => Change(() => Layout.Move(-1)), () => Layout.Current.Tabs.Count > 1);
        Register("Later", "Move tab right", "\uE72A", () => Change(() => Layout.Move(1)), () => Layout.Current.Tabs.Count > 1);
        Register("Next", "Next tab", "\uE76C", () => SelectView(() => Layout.Cycle(1)), () => Layout.All.Count() > 1);
        Register("CloseTab", "Close tab", "\uE711", () => CloseView(Layout.Active!), () => Layout.Active != null);

        FileMenu.Items.Insert(0, MenuFor("NewProfile"));
        FileMenu.Items.Insert(1, MenuFor("NewTable"));
        FileMenu.Items.Insert(2, MenuFor("NewBroker"));
        FileMenu.Items.Insert(3, MenuFor("Save", "Ctrl+S"));
        FileMenu.Items.Insert(4, new Separator());
        foreach (var id in new[] { "RenameTable", "DeleteTable" }) EditMenu.Items.Add(MenuFor(id));
        foreach (var id in new[] { "PlcSettings", "Start", "Stop", "DeleteProfile" }) ConnectionMenu.Items.Add(MenuFor(id));
        ConnectionMenu.Items.Add(new Separator());
        foreach (var id in new[] { "BrokerSettings", "DeleteBroker" }) ConnectionMenu.Items.Add(MenuFor(id));
        foreach (var id in new[] { "Explorer", "Output", "Theme", "Reset" }) ViewMenu.Items.Add(MenuFor(id));
        foreach (var id in new[] { "SplitRight", "SplitBelow", "Merge", "Other", "Earlier", "Later", "Next", "CloseTab" })
            WindowMenu.Items.Add(MenuFor(id, id switch { "Next" => "Ctrl+Tab", "CloseTab" => "Ctrl+W", _ => "" }));
        foreach (var id in new[] { "NewProfile", "NewTable", "Save" }) Tools.Children.Add(ToolFor(id));
        SessionTools.Children.Add(ToolFor("PlcSettings", true));
        SessionTools.Children.Add(ToolFor("Start"));
        SessionTools.Children.Add(ToolFor("Stop"));
        foreach (var id in new[] { "Explorer", "Output", "SplitRight", "SplitBelow", "Other", "Theme" })
            ViewTools.Children.Add(ToolFor(id, true));
    }

    private MenuItem MenuFor(string id, string hint = "")
    {
        var action = _actions[id];
        return new MenuItem { Header = action.Label, Icon = Glyph(action.Icon), Command = action,
            InputGestureText = hint }.Id("Menu:" + id);
    }

    private Button ToolFor(string id, bool compact = false, string? label = null)
    {
        var action = _actions[id];
        var button = Tool(label ?? action.Label, id, action.Icon, compact);
        button.Command = action;
        return button;
    }

    private void HandleShortcut(object sender, KeyEventArgs e)
    {
        if (_session == null || _session.Changing || _storageBusy) return;
        if (e.Key == Key.F6)
        {
            e.Handled = true;
            if (!FinishEditing()) return;
            if (Explorer.IsKeyboardFocusWithin || LogFilter.IsKeyboardFocusWithin && !Layout.ShowExplorer)
            {
                if (Layout.Active is { } id) _tabs[id].Focus();
                else Panes.MoveFocus(new(FocusNavigationDirection.First));
            }
            else if (Panes.IsKeyboardFocusWithin && Layout.ShowOutput) LogFilter.Focus();
            else if (Layout.ShowExplorer) ExplorerItems.Children.OfType<Button>().FirstOrDefault()?.Focus();
            else if (Layout.Active is { } current) _tabs[current].Focus();
            else Panes.MoveFocus(new(FocusNavigationDirection.First));
        }
        if (WorkspaceShortcut.Resolve(e.Key, Keyboard.Modifiers) is not { } shortcut) return;
        e.Handled = true;
        if (shortcut == "Previous")
        {
            if (FinishEditing()) SelectView(() => Layout.Cycle(-1));
        }
        else _actions[shortcut].Execute(null);
    }

    private bool FinishEditing() => _views.Values.OfType<WatchView>().All(view => view.Commit());

    private void ShortcutsClick(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "Ctrl+S    Save changes\nCtrl+W    Close active view\nCtrl+Tab    Next view\nCtrl+Shift+Tab    Previous view\nF6    Focus next pane\n\nUse Explorer to reopen a closed table. Use Window to split, reorder or join tabs.",
        "Keyboard shortcuts");

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (_storageBusy || _plc.State != Runtime.PlcState.Offline || !AllBrokersOffline || _session?.Dirty == true)
        {
            Notify("Save your changes and disconnect the PLC and brokers before importing.", true);
            return;
        }
        var dialog = new OpenFileDialog { Title = "Import CommTest", Filter = "CommTest export|commtest.json" };
        if (dialog.ShowDialog(this) != true) return;
        if (!FlushLayout()) return;
        var file = dialog.FileName;
        await StorageOperationAsync(async () =>
        {
            var result = await Task.Run(() => _store.Import(file));
            if (!result.AlreadyImported || _document == null || _document.Revision == null)
                await ReloadWorkspaceAsync();
            if (_document is null) throw new InvalidOperationException(StorageInfo.Text);
            return $"{(result.AlreadyImported ? "Already imported" : "Imported")} · {result.ProfileCount} PLC profiles · {result.ConnectionCount} SQLite connections · Offline";
        });
    }

    private async void RollbackClick(object sender, RoutedEventArgs e)
    {
        if (_storageBusy) return;
        var dialog = new OpenFolderDialog { Title = "Choose a parent folder for a new rollback copy" };
        if (dialog.ShowDialog(this) != true) return;
        var parent = dialog.FolderName;
        await StorageOperationAsync(async () =>
        {
            var path = await Task.Run(() => _store.RollbackCopy(parent));
            return $"Verified rollback copy at {path}. Check addresses in the 1.x reader before use.";
        });
    }

    private async void RecoverClick(object sender, RoutedEventArgs e)
    {
        if (_storageBusy || _document != null || _plc.State != Runtime.PlcState.Offline) return;
        var source = Enum.Parse<RecoverySource>((string)((MenuItem)sender).Tag);
        var label = source == RecoverySource.Import ? "the verified import" : "the previous save";
        if (MessageBox.Show(this, $"Repair unreadable data from {label}? A separate copy of the current files will be preserved. Any damaged imported database will be recovered from the verified backup.",
            "Recover offline", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await StorageOperationAsync(async () =>
        {
            var path = await Task.Run(() => _store.Recover(source));
            await ReloadWorkspaceAsync();
            if (_document is null) throw new InvalidOperationException(StorageInfo.Text);
            return $"Recovered offline. Original files preserved at {path}.";
        });
    }

    private async Task StorageOperationAsync(Func<Task<string>> operation)
    {
        _storageBusy = true;
        IsEnabled = false;
        try { Notify(await operation()); }
        catch (Exception error) { Notify($"Storage operation failed. Check the source and backup. {error.Message}", true); }
        finally { IsEnabled = true; _storageBusy = false; }
    }

    private void AboutClick(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, $"DBI.CommLab {ProductVersion} · Windows x64", "About DBI.CommLab");
}
