using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DBI.CommLab.Models;
using DBI.CommLab.Runtime;
using DBI.CommLab.UI;
using DBI.CommLab.Workspace;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab;

public partial class MainWindow
{
    private sealed class WatchView : UserControl
    {
        private readonly MainWindow _shell;
        private readonly PlcProfile _profile;
        private readonly WatchTable _table;
        private readonly ViewId _id;
        private readonly DataGrid _grid;
        private readonly Button _add, _write, _edit;
        private readonly TextBlock _state, _count;
        private readonly Grid _area;
        private readonly WorkspaceViewport _viewport;
        private bool? _showSecondary;
        private bool _editingCell;
        private Register? Row => _grid.SelectedItem as Register;

        public WatchView(MainWindow shell, ViewId id, PlcProfile profile, WatchTable table)
        {
            _shell = shell;
            _id = id;
            _profile = profile;
            _table = table;
            this.Id("View:" + id.AutomationKey, table.Name);
            var panel = new DockPanel { ClipToBounds = true };
            Content = panel;
            var header = new DockPanel { Height = 32, Margin = new Thickness(10, 0, 3, 0) };
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            header.Children.Add(actions);
            _edit = Action("Edit tag", "Edit:" + id.AutomationKey, Edit, "\uE70F", true);
            _write = Action("Write…", "Write:" + id.AutomationKey, RequestWrite, "\uE74E");
            actions.Children.Add(_edit);
            actions.Children.Add(_write);
            var columns = Action("Show or hide secondary columns", "Columns:" + id.AutomationKey,
                ToggleColumns, "\uE8FD", true);
            actions.Children.Add(columns);
            _state = Text("", "Muted", 12);
            _state.Id("Target:" + id.AutomationKey);
            header.Children.Add(_state);
            _area = new Grid { ClipToBounds = true };
            _area.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _area.RowDefinitions.Add(new() { Height = GridLength.Auto });
            // Ignore the previous table's desired height during the next parent measure.
            _viewport = new WorkspaceViewport { Child = _area };
            panel.Children.Add(_viewport);
            _grid = new DataGrid
            {
                AutoGenerateColumns = false, ItemsSource = table.Registers, HeadersVisibility = DataGridHeadersVisibility.Column,
                CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false, CanUserReorderColumns = false,
                SelectionUnit = DataGridSelectionUnit.FullRow, SelectionMode = DataGridSelectionMode.Single,
                RowHeight = 28, ColumnHeaderHeight = 28, BorderThickness = new Thickness(0), MinHeight = 0, Height = 28,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                EnableRowVirtualization = true, FontSize = 13, RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.Collapsed
            }.Id("Grid:" + id.AutomationKey, table.Name);
            _grid.SetResourceReference(BackgroundProperty, "Panel");
            _grid.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Rule");
            _grid.SetResourceReference(ForegroundProperty, "Ink");
            _grid.RowStyle = Controls.Style("WatchRow");
            _grid.CellStyle = Controls.Style("WatchCell");
            _grid.ColumnHeaderStyle = Controls.Style("WatchHeader");
            VirtualizingPanel.SetVirtualizationMode(_grid, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(_grid, true);
            foreach (var (label, source, width, min, style) in new[]
            {
                ("Name", "TagName", 1.55, 110, "PlainCell"), ("Address", "Address", 1.2, 94, "NumberCell"),
                ("Type", "DataType", .75, 66, "PlainCell"), ("Value", "Value", 1.2, 90, "NumberCell"),
                ("Quality", "Quality", .85, 80, "QualityCell"), ("R/W", "RwMode", .55, 52, "PlainCell"),
                ("Last update", "LastUpdate", 1.2, 120, "NumberCell")
            })
            {
                _grid.Columns.Add(new DataGridTextColumn
                {
                    Header = label, Binding = new Binding(source)
                    {
                        Mode = _grid.Columns.Count < 2 ? BindingMode.TwoWay : BindingMode.OneWay,
                        UpdateSourceTrigger = UpdateSourceTrigger.Explicit
                    },
                    MinWidth = min, Width = new DataGridLength(width, DataGridLengthUnitType.Star),
                    ElementStyle = Controls.Style(style), IsReadOnly = _grid.Columns.Count > 1,
                    EditingElementStyle = Controls.Style("CellEditing")
                });
            }
            _grid.PreparingCellForEdit += (_, e) =>
            {
                _editingCell = true;
                var input = (TextBox)e.EditingElement;
                var draft = input.Text;
                BindingOperations.ClearBinding(input, TextBox.TextProperty);
                input.Text = draft;
                input.Id("CellEditor", "Edit " + e.Column.Header);
                input.SelectAll();
            };
            _grid.CurrentCellChanged += (_, _) =>
            {
                if (_grid.CurrentCell.Item is Register current && Row != current) _grid.SelectedItem = current;
            };
            _grid.CellEditEnding += EndCell;
            _grid.SelectionChanged += (_, _) => Refresh();
            _grid.PreviewKeyDown += HandleGridKey;
            _grid.LoadingRow += (_, e) =>
            {
                var item = e.Row;
                if (item.ContextMenu != null) return;
                item.PreviewMouseRightButtonDown += (_, _) => { if (Commit()) item.IsSelected = true; };
                var menu = new ContextMenu();
                MenuItem AddItem(string title, Action click)
                {
                    var action = new MenuItem { Header = title };
                    action.Click += (_, _) => { if (Commit() && Row == item.Item) click(); };
                    menu.Items.Add(action);
                    return action;
                }
                AddItem("Edit tag…", Edit);
                var send = AddItem("Write…", RequestWrite);
                AddItem("Delete tag…", Delete);
                menu.Opened += (_, _) => send.IsEnabled = Row != null && shell._plc.CanWrite(profile, Row);
                item.ContextMenu = menu;
            };
            _area.Children.Add(_grid);
            var bottom = new DockPanel { Height = 32, Margin = new Thickness(2, 0, 8, 0) };
            Grid.SetRow(bottom, 1);
            _area.Children.Add(bottom);
            _add = Action("Add tag", "Add:" + id.AutomationKey, Add, "\uE710");
            _add.ToolTip = "Add one or more tags (Insert)";
            _add.SetResourceReference(ForegroundProperty, "Accent");
            bottom.Children.Add(_add);
            _count = Text("", "Muted", 12);
            _count.HorizontalAlignment = HorizontalAlignment.Right;
            bottom.Children.Add(_count);
            _viewport.SizeChanged += (_, _) => SizeTable();
            _grid.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
                new System.Windows.Controls.Primitives.DragCompletedEventHandler((_, _) => SizeTable()), true);
            Loaded += (_, _) => { SizeTable(); Refresh(); };
            Refresh();
        }

        private void ToggleColumns()
        {
            _showSecondary = _grid.Columns[6].Visibility != Visibility.Visible;
            SizeTable();
        }

        private void SizeTable()
        {
            if (_viewport.ActualHeight <= 0) return;
            var width = _viewport.ActualWidth;
            _grid.Columns[6].Visibility = (_showSecondary ?? width >= 662) ? Visibility.Visible : Visibility.Collapsed;
            _grid.Columns[5].Visibility = (_showSecondary ?? width >= 560) ? Visibility.Visible : Visibility.Collapsed;
            _grid.Columns[2].Visibility = (_showSecondary ?? width >= 486) ? Visibility.Visible : Visibility.Collapsed;
            // Give short tables their natural height. A finite viewport keeps the virtualized long table scrollable.
            double needed = _grid.ColumnHeaderHeight + _grid.RowHeight * _table.Registers.Count + 2;
            var required = _grid.Columns.Where(c => c.Visibility == Visibility.Visible)
                .Sum(c => c.Width.IsStar ? c.MinWidth : Math.Max(c.MinWidth, c.Width.DisplayValue));
            // A fractional pixel of rounding on star columns can otherwise create both scrollbars
            // when WPF replaces the Fluent theme resources. Preserve overflow for genuinely wide content.
            bool wide = required + SystemParameters.VerticalScrollBarWidth >= width;
            _grid.HorizontalScrollBarVisibility = wide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            if (wide) needed += SystemParameters.HorizontalScrollBarHeight;
            _grid.Height = Math.Min(needed, Math.Max(0, _viewport.ActualHeight - 32));
        }

        public void Refresh()
        {
            var active = _shell._session?.ActiveProfile == _profile;
            var state = active ? _shell._plc.State.ToString() : "Inactive";
            var detail = $"{_profile.Name}  ·  {_profile.Protocol}  ·  {_profile.Host}:{_profile.Port}  ·  {state}";
            if (_state.Text != detail) _state.ToolTip = _state.Text = detail;
            _state.SetResourceReference(TextBlock.ForegroundProperty, active && _shell._plc.State == PlcState.Connected ? "Positive" : "Muted");
            _count.Text = $"{_table.Registers.Count:N0} tags";
            _write.IsEnabled = Row is { } row && _shell._plc.CanWrite(_profile, row);
            _edit.IsEnabled = Row != null && !_shell._plc.Writing;
            _add.IsEnabled = !_shell._plc.Writing;
        }

        private void HandleGridKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F2 && _grid.CurrentCell.Column is { IsReadOnly: false })
            {
                e.Handled = _grid.BeginEdit();
            }
            else if (e.Key == Key.Insert)
            {
                e.Handled = true;
                Add();
            }
            else if (e.Key == Key.Delete && e.OriginalSource is not TextBox)
            {
                e.Handled = true;
                Delete();
            }
        }

        public bool Commit() => !_grid.IsLoaded ||
            _grid.CommitEdit(DataGridEditingUnit.Cell, true) && !_editingCell && _grid.CommitEdit(DataGridEditingUnit.Row, true);

        private void EndCell(object? sender, DataGridCellEditEndingEventArgs args)
        {
            _editingCell = false;
            if (args.EditAction != DataGridEditAction.Commit || args.Row.Item is not Register row) return;
            var editor = (TextBox)args.EditingElement;
            var text = editor.Text.Trim();
            bool name = args.Column.DisplayIndex == 0;
            if (text == (name ? row.TagName : row.Address)) return;
            var error = name ? string.IsNullOrEmpty(text) ? "Enter a tag name." : null :
                PlcRules.AddressError(_profile.Protocol, text, row.DataType);
            if (error == null && !name)
            {
                try { PlcRules.Resolve(PlcRules.Connection(_profile), text, row.DataType); }
                catch (ArgumentException ex) { error = ex.Message; }
            }
            if (error != null || _shell._plc.Writing)
            {
                _editingCell = true;
                args.Cancel = true;
                _shell.Notify(error ?? "Finish the current write first.", true);
                return;
            }
            if (name) row.TagName = text;
            else
            {
                row.Address = text;
                if (!PlcRules.Writable(_profile.Protocol, text, row.DataType)) row.RwMode = "R";
                ResetSample(row);
            }
            Edited(false);
        }

        private void Edited(bool rowsChanged)
        {
            if (rowsChanged)
            {
                _grid.Items.Refresh();
                SizeTable();
                var key = _shell._explorerButtons[_id];
                key.ToolTip = $"{_profile.Name} · {_table.Name} · {_table.Registers.Count} tags";
            }
            _shell._plc.Edited(_profile);
            _shell.Dirty();
            Refresh();
        }

        private void RequestWrite()
        {
            if (Row is { } row) _shell.Write(_profile, row);
        }

        private void Delete()
        {
            if (!Commit() || Row is not { } row || _shell._plc.Writing) return;
            if (!Dialog.Confirm(_shell, "Delete tag", $"Delete {row.TagName} · {row.Address} from {_table.Name} in {_profile.Name}?", "Delete")) return;
            _table.Registers.Remove(row);
            Edited(true);
            _add.Focus();
        }

        private void Add()
        {
            if (!Commit() || _shell._plc.Writing) return;
            _add.Focus();
            if (!EditTags(null))
            {
                FocusManager.SetFocusedElement(_shell, _add);
                _add.Focus();
                // The grid can restore its current cell at input priority after a modal closes.
                Dispatcher.InvokeAsync(() =>
                {
                    if (IsLoaded && _shell.IsActive && (_grid.IsKeyboardFocusWithin || _add.IsKeyboardFocusWithin))
                        _add.Focus();
                }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
        }

        private void Edit()
        {
            if (Commit() && Row is { } row && !_shell._plc.Writing) EditTags(row);
        }

        private bool EditTags(Register? existing)
        {
            var dialog = new Dialog(_shell, existing == null ? "Add tags" : "Edit tag",
                $"{_profile.Name} · {_profile.Protocol} · {_table.Name}", existing == null ? "Add" : "Apply", enterAccepts: true);
            var name = dialog.Input("Tag name", "TagName", existing?.TagName ?? "Tag", true);
            var type = dialog.Field("Data type", "TagType", Choice(PlcRules.Types, existing?.DataType ?? "Int16"));
            string TypeName() => (string)type.SelectedItem;
            var address = dialog.Input("Address", "TagAddress", existing?.Address ?? PlcRules.Example(_profile.Protocol, TypeName()));
            var initial = address.Text;
            var access = dialog.Field("Access", "TagAccess", Choice(["R", "W"], existing?.RwMode ?? "R"));
            void CheckAccess()
            {
                access.IsEnabled = PlcRules.Writable(_profile.Protocol, address.Text, TypeName());
                if (!access.IsEnabled) access.SelectedItem = "R";
            }
            CheckAccess();
            address.TextChanged += (_, _) => CheckAccess();
            type.SelectionChanged += (_, _) =>
            {
                if (existing == null && address.Text == initial)
                    initial = address.Text = PlcRules.Example(_profile.Protocol, TypeName());
                CheckAccess();
            };
            var count = existing == null ? dialog.Input("Sequential tags (1–100)", "TagCount", "1") : null;
            List<string> addresses = [];
            dialog.Validate = () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text)) return "Enter a tag name.";
                try { addresses = PlcRules.Addresses(_profile.Protocol, address.Text, TypeName(), count == null ? 1 : Number(count)); }
                catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { return e.Message; }
                return null;
            };
            if (dialog.ShowDialog() != true) return false;
            Register? last = existing;
            for (int i = 0; i < addresses.Count; i++)
            {
                var row = existing ?? new Register();
                var target = addresses.Count == 1 ? address.Text.Trim() : addresses[i];
                if (row.Address != target || row.DataType != TypeName()) ResetSample(row);
                row.TagName = name.Text.Trim() + (addresses.Count > 1 ? "_" + (i + 1) : "");
                row.Address = target;
                row.DataType = TypeName();
                row.RwMode = access.IsEnabled ? (string)access.SelectedItem : "R";
                if (existing == null) _table.Registers.Add(row);
                last = row;
            }
            Edited(existing == null);
            if (last != null)
            {
                _grid.SelectedItem = last;
                _grid.ScrollIntoView(last);
            }
            return true;
        }
    }
}
