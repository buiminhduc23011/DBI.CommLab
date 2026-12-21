using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DBI.CommLab.Models;
using DBI.CommLab.UI;
using DBI.CommLab.Workspace;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab;

public partial class MainWindow
{
    private readonly Dictionary<ViewId, FrameworkElement> _views = [];
    private readonly Dictionary<TabGroup, Decorator> _hosts = [];
    private readonly Dictionary<ViewId, Button> _explorerButtons = [];
    private readonly Dictionary<TabGroup, List<(Button Button, string Key)>> _groupTools = [];
    private readonly Dictionary<ViewId, Button> _tabs = [];
    private bool Compact => ActualWidth < 1140;

    private void Render()
    {
        RefreshCommands();
        RenderExplorer();
        FitPanels();
        foreach (var host in _hosts.Values) host.Child = null;
        _hosts.Clear();
        _groupTools.Clear();
        _tabs.Clear();
        Panes.Children.Clear();
        Panes.ColumnDefinitions.Clear();
        Panes.RowDefinitions.Clear();
        if (Layout.Primary.Selected == null)
        {
            Panes.Children.Add(Welcome());
            return;
        }
        var primary = Group(Layout.Primary);
        if (Layout.IsSplit)
        {
            bool right = Layout.Division == Division.Right;
            var divider = new GridSplitter
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext, ResizeDirection = right ? GridResizeDirection.Columns : GridResizeDirection.Rows
            }.Id("SplitGrip", "Resize documents");
            divider.DragCompleted += (_, _) => RememberFraction();
            divider.KeyUp += (_, e) =>
            {
                if (right ? e.Key is Key.Left or Key.Right : e.Key is Key.Up or Key.Down) RememberFraction();
            };
            var secondary = Group(Layout.Secondary);
            if (right)
            {
                Panes.ColumnDefinitions.Add(new() { Width = new(Layout.Fraction, GridUnitType.Star), MinWidth = 230 });
                Panes.ColumnDefinitions.Add(new() { Width = new(4) });
                Panes.ColumnDefinitions.Add(new() { Width = new(1 - Layout.Fraction, GridUnitType.Star), MinWidth = 230 });
                Grid.SetColumn(divider, 1);
                Grid.SetColumn(secondary, 2);
            }
            else
            {
                Panes.RowDefinitions.Add(new() { Height = new(Layout.Fraction, GridUnitType.Star), MinHeight = 120 });
                Panes.RowDefinitions.Add(new() { Height = new(4) });
                Panes.RowDefinitions.Add(new() { Height = new(1 - Layout.Fraction, GridUnitType.Star), MinHeight = 120 });
                Grid.SetRow(divider, 1);
                Grid.SetRow(secondary, 2);
            }
            Panes.Children.Add(secondary);
            Panes.Children.Add(divider);
        }
        Panes.Children.Add(primary);
        PaintActive();
    }

    private void RememberFraction()
    {
        UpdateLayout();
        Layout.Fraction = Layout.Division == Division.Right
            ? Panes.ColumnDefinitions[0].ActualWidth / (Panes.ActualWidth - 4)
            : Panes.RowDefinitions[0].ActualHeight / (Panes.ActualHeight - 4);
        LayoutChanged();
    }

    private void FitPanels()
    {
        double availableWidth = Viewport.ActualWidth > 0 ? Viewport.ActualWidth : Width;
        double availableHeight = Viewport.ActualHeight > 0 ? Viewport.ActualHeight : Height;
        double maxWidth = Math.Max(154, availableWidth - Shell.ColumnDefinitions[2].MinWidth - 4);
        double maxHeight = Math.Max(78, availableHeight - Body.RowDefinitions[0].MinHeight - 4);
        ExplorerWidth.MaxWidth = maxWidth;
        OutputHeight.MaxHeight = maxHeight;
        var width = Math.Clamp(Layout.ExplorerWidth, 154, maxWidth);
        var height = Math.Clamp(Layout.OutputHeight, 78, maxHeight);
        if (Compact && !Layout.CustomExplorerWidth) width = Math.Min(width, 184);
        if (Compact && !Layout.CustomOutputHeight) height = Math.Min(height, 110);
        ExplorerWidth.MinWidth = Layout.ShowExplorer ? 154 : 0;
        ExplorerWidth.Width = new(Layout.ShowExplorer ? width : 0);
        ExplorerGrip.Width = new(Layout.ShowExplorer ? 4 : 0);
        OutputHeight.MinHeight = Layout.ShowOutput ? 78 : 0;
        OutputHeight.Height = new(Layout.ShowOutput ? height : 0);
        OutputGrip.Height = new(Layout.ShowOutput ? 4 : 0);
        Explorer.Visibility = Layout.ShowExplorer ? Visibility.Visible : Visibility.Collapsed;
        Output.Visibility = Layout.ShowOutput ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PanelResized(object sender, RoutedEventArgs args)
    {
        if (_session == null) return;
        if (args is KeyEventArgs key && key.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        UpdateLayout();
        if (((GridSplitter)sender).ResizeDirection == GridResizeDirection.Columns)
        {
            if (!Layout.ShowExplorer) return;
            Layout.ExplorerWidth = ExplorerWidth.ActualWidth;
            Layout.CustomExplorerWidth = true;
        }
        else
        {
            if (!Layout.ShowOutput) return;
            Layout.OutputHeight = OutputHeight.ActualHeight;
            Layout.CustomOutputHeight = true;
        }
        LayoutChanged();
    }

    private void RenderExplorer()
    {
        ExplorerItems.Children.Clear();
        _explorerButtons.Clear();
        ExplorerItems.Children.Add(new TextBlock { Text = "PLC profiles", Style = Controls.Style("Caption"), Margin = new Thickness(8, 5, 0, 5) });
        foreach (var p in _document!.Profiles)
        {
            bool active = Layout.ActiveProfileId == p.Id;
            var name = Tool(p.Name, "Activate:" + p.Id, "\uE968");
            name.ToolTip = active ? $"Active PLC · {p.Name} · {p.Protocol}" : $"Activate {p.Name} · {p.Protocol}";
            name.HorizontalContentAlignment = HorizontalAlignment.Left;
            name.FontWeight = FontWeights.SemiBold;
            if (active) name.SetResourceReference(ForegroundProperty, "Accent");
            name.Click += (_, _) => Activate(p.Id);
            name.ContextMenu = new();
            var activate = new MenuItem { Header = "Activate profile" };
            activate.Click += (_, _) => Activate(p.Id);
            name.ContextMenu.Items.Add(activate);
            if (active) name.ContextMenu.Items.Add(MenuFor("NewTable"));
            ExplorerItems.Children.Add(name);
            foreach (var table in p.WatchTables)
            {
                var id = ViewId.Watch(p.Id, table.Id);
                var item = Action(table.Name, "Open:" + id.AutomationKey, () => OpenView(id), "\uE80A");
                _explorerButtons.Add(id, item);
                item.Margin = new Thickness(16, 0, 0, 0);
                item.HorizontalContentAlignment = HorizontalAlignment.Left;
                item.ToolTip = $"{p.Name} · {table.Name} · {table.Registers.Count} tags";
                if (id == Layout.Active) item.SetResourceReference(BackgroundProperty, "Tint");
                ExplorerItems.Children.Add(item);
            }
        }
        if (_document.Profiles.Count == 0)
            ExplorerItems.Children.Add(Action("New PLC", "ExplorerNew", () => _actions["NewProfile"].Execute(null), "\uE710"));
    }

    private FrameworkElement Group(TabGroup group)
    {
        var container = new DockPanel { ClipToBounds = true };
        var row = new DockPanel { Height = 32 };
        row.SetResourceReference(Panel.BackgroundProperty, "Rail");
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tools, Dock.Right);
        _groupTools[group] = [];
        if (TableOf(group.Selected) != null)
        {
            foreach (var key in new[] { "RenameTable", "DeleteTable" })
            {
                var item = _actions[key];
                var button = Action(item.Label, key + (group == Layout.Current ? "" : ":other"), () =>
                {
                    SetActive(group);
                    item.Execute(null);
                }, item.Icon, true);
                button.Padding = new Thickness(6, 0, 6, 0);
                tools.Children.Add(button);
                _groupTools[group].Add((button, key));
            }
        }
        row.Children.Add(tools);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = tabs, Focusable = false };
        scroll.PreviewMouseWheel += (_, e) => { scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta); e.Handled = true; };
        row.Children.Add(scroll);
        foreach (var id in group.Tabs)
        {
            var tab = new StackPanel { Orientation = Orientation.Horizontal };
            var name = TableOf(id)?.Name ?? id.Owner;
            var activate = Action(name, "Tab:" + id.AutomationKey, () => OpenView(id), "\uE80A");
            activate.ToolTip = $"{OwnerOf(id)?.Name} · {name}";
            activate.MaxWidth = 238;
            activate.Padding = new Thickness(8, 1, 4, 1);
            activate.ContextMenu = new();
            foreach (var command in new[] { "Earlier", "Later", "Other", "SplitRight", "SplitBelow", "Merge", "RenameTable", "DeleteTable", "CloseTab" })
                activate.ContextMenu.Items.Add(MenuFor(command));
            activate.ContextMenuOpening += (_, args) =>
            {
                if (Layout.Active == id) return;
                args.Handled = true;
                OpenView(id);
                if (Layout.Active != id) return;
                var target = _tabs[id];
                target.ContextMenu.PlacementTarget = target;
                target.ContextMenu.IsOpen = true;
            };
            activate.PreviewMouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) { CloseView(id); e.Handled = true; } };
            _tabs[id] = activate;
            var close = Action("Close " + name, "Close:" + id.AutomationKey, () => CloseView(id), "\uE711", true);
            close.Padding = new Thickness(4, 1, 6, 1);
            tab.Children.Add(activate);
            tab.Children.Add(close);
            var border = new Border { Child = tab, BorderThickness = new Thickness(0, 2, 0, 0) };
            if (group.Selected == id)
            {
                border.SetResourceReference(Border.BackgroundProperty, "Panel");
                border.Loaded += (_, _) => border.BringIntoView();
            }
            tabs.Children.Add(border);
        }
        DockPanel.SetDock(row, Dock.Top);
        container.Children.Add(row);

        var selected = group.Selected!;
        if (!_views.TryGetValue(selected, out var body)) _views[selected] = body = CreateView(selected);
        var host = new Border { Child = body, ClipToBounds = true };
        host.PreviewMouseDown += (_, _) => SetActive(group);
        host.GotKeyboardFocus += (_, _) => SetActive(group);
        _hosts.Add(group, host);
        container.Children.Add(host);
        return container;
    }

    private void SetActive(TabGroup group)
    {
        if (Layout.Current == group) return;
        Layout.SecondaryActive = group == Layout.Secondary;
        PaintActive();
        RefreshCommands();
        LayoutChanged();
    }

    private void PaintActive()
    {
        foreach (var (id, button) in _explorerButtons)
            button.SetResourceReference(BackgroundProperty, id == Layout.Active ? "Tint" : "Rail");
        foreach (var (group, buttons) in _groupTools)
            foreach (var (button, key) in buttons)
                button.Id(key + (group == Layout.Current ? "" : ":other"));
        foreach (var (id, tab) in _tabs)
        {
            var border = (Border)((StackPanel)tab.Parent).Parent;
            var selected = Layout.Primary.Selected == id || Layout.Secondary.Selected == id;
            border.SetResourceReference(Border.BackgroundProperty, selected ? "Panel" : "Rail");
            border.SetResourceReference(Border.BorderBrushProperty, id == Layout.Active ? "Accent" : selected ? "Rule" : "Rail");
            tab.SetResourceReference(ForegroundProperty, id == Layout.Active ? "Accent" : "Ink");
            tab.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private FrameworkElement Welcome()
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(Text(_document!.Profiles.Count > 0 ? "Open a table from Explorer" : "Set up your workspace", "Ink", 22));
        var hint = Text("Sessions stay offline until you connect.", "Muted");
        hint.Margin = new Thickness(0, 8, 0, 16);
        panel.Children.Add(hint);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(Action("New PLC", "WelcomeNew", () => _actions["NewProfile"].Execute(null), "\uE710"));
        if (_document.Profiles.Count == 0)
            actions.Children.Add(Action("Import CommTest…", "WelcomeImport", () => ImportClick(this, new()), "\uE8E5"));
        else
            actions.Children.Add(Action("Open table", "WelcomeOpen", () =>
            {
                Layout.ShowExplorer = true;
                FitPanels();
                ExplorerItems.MoveFocus(new(FocusNavigationDirection.First));
                LayoutChanged();
            }, "\uE8E5"));
        panel.Children.Add(actions);
        return panel;
    }

    private FrameworkElement CreateView(ViewId id)
    {
        var p = OwnerOf(id)!;
        var table = TableOf(id)!;
        var panel = new DockPanel();
        var header = Text($"{p.Protocol}    ·    {p.Name}    ·    {p.Host}:{p.Port}", "Muted");
        header.Margin = new Thickness(12, 8, 12, 8);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            ItemsSource = table.Registers, RowHeight = 28, ColumnHeaderHeight = 28, BorderThickness = new Thickness(0)
        };
        foreach (var (label, source) in new[] { ("Name", "TagName"), ("Address", "Address"), ("Type", "DataType"),
            ("Value", "Value"), ("Quality", "Quality"), ("R/W", "RwMode"), ("Last update", "LastUpdate") })
            grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new System.Windows.Data.Binding(source), MinWidth = label == "Name" ? 120 : 78,
                Width = new DataGridLength(1, DataGridLengthUnitType.Star), ElementStyle = Controls.Style(
                    label is "Address" or "Value" or "Last update" ? "NumberCell" : "PlainCell") });
        grid.SizeChanged += (_, _) =>
        {
            grid.Columns[6].Visibility = grid.ActualWidth < 650 ? Visibility.Collapsed : Visibility.Visible;
            grid.Columns[5].MinWidth = 46;
        };
        panel.Children.Add(grid);
        return new UserControl { Content = panel }.Id("View:" + id.AutomationKey, table.Name);
    }
}
