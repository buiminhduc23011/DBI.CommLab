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

namespace DBI.CommLab;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly Runtime.PlcRuntime _plc = new();
    public string PlcState => _plc.State.ToString();
    private bool _closed;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        Closing += async (_, args) =>
        {
            if (_closed) return;
            args.Cancel = true;
            if (!IsEnabled) return;
            IsEnabled = false;
            await System.Windows.Threading.Dispatcher.Yield();
            try { await _plc.DisposeAsync(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "PLC disconnect error"); }
            _closed = true;
            Close();
        };
    }
}
