using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using DBI.CommLab.Storage;
using Microsoft.Win32;

namespace DBI.CommLab;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly Runtime.PlcRuntime _plc = new();
    private readonly WorkspaceStore _store = new(WorkspaceStore.DefaultRoot());
    private WorkspaceDocument? _document;
    private bool _storageBusy;
    public string PlcState => _plc.State.ToString();
    private bool _closed, _initializing = true, _closeRequested;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        IsEnabled = false;
        Loaded += async (_, _) =>
        {
            await ReloadWorkspaceAsync();
            _initializing = false;
            if (_closeRequested) Close();
            else IsEnabled = true;
        };
        Closing += async (_, args) =>
        {
            if (_closed) return;
            args.Cancel = true;
            if (_initializing) { _closeRequested = true; return; }
            if ((!IsEnabled && !_closeRequested) || _storageBusy) return;
            _closeRequested = false;
            IsEnabled = false;
            await System.Windows.Threading.Dispatcher.Yield();
            try { await _plc.DisposeAsync(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "PLC disconnect error"); }
            _closed = true;
            Close();
        };
    }

    private static string ProductVersion => typeof(App).Assembly.GetName().Version!.ToString(3);

    private async Task ReloadWorkspaceAsync()
    {
        try
        {
            _document = await Task.Run(_store.Load);
            StorageInfo.Text = $"{_document.Profiles.Count} PLC profiles · Offline";
        }
        catch (Exception error)
        {
            _document = null;
            StorageInfo.Text = $"Cannot open workspace. Preserve the original and restore a verified backup. {error.Message}";
        }
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (_storageBusy || _plc.State != Runtime.PlcState.Offline) return;
        var dialog = new OpenFileDialog { Title = "Import CommTest", Filter = "CommTest export|commtest.json" };
        if (dialog.ShowDialog(this) != true) return;
        var file = dialog.FileName;
        await StorageOperationAsync(async () =>
        {
            var result = await Task.Run(() => _store.Import(file));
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
        try { StorageInfo.Text = await operation(); }
        catch (Exception error) { StorageInfo.Text = $"Storage operation failed. Check the source and backup. {error.Message}"; }
        finally { IsEnabled = true; _storageBusy = false; }
    }

    private void AboutClick(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, $"DBI.CommLab {ProductVersion} · Windows x64", "About DBI.CommLab");
}
