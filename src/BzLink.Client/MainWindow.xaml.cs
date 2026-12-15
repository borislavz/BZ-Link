using System.Windows;
using BzLink.Protocol;

namespace BzLink.Client;

public partial class MainWindow : Window
{
    private readonly string _brokerUrl;
    private readonly int _sessionPort;
    private CancellationTokenSource? _cts;
    private BrokerPairingSession? _pairing;
    private SessionServer? _lanServer;
    private DiscoveryResponder? _discovery;

    public MainWindow(string brokerUrl, int sessionPort)
    {
        _brokerUrl = brokerUrl;
        _sessionPort = sessionPort;
        InitializeComponent();
        BrokerText.Text = $"Broker: {_brokerUrl}";
        VersionText.Text = AppVersion.Display;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _cts = new CancellationTokenSource();
        FirewallHelper.EnsureOnStartup(_sessionPort, ProtocolConstants.DiscoveryPort);

        try
        {
            _discovery = new DiscoveryResponder(_sessionPort);
            _lanServer = new SessionServer(_sessionPort);
            await _discovery.StartAsync(_cts.Token);
            await _lanServer.StartAsync(_cts.Token);
            _lanServer.FpsUpdated += OnFpsUpdated;
            StatusText.Text = "LAN listening. Registering pairing code…";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"LAN start warning: {ex.Message}";
        }

        _ = RunPairingAsync();
    }

    private void OnFpsUpdated(double fps) =>
        Dispatcher.Invoke(() => FpsText.Text = $"{fps:0.#} FPS");

    private async Task RunPairingAsync()
    {
        if (_cts is null) return;
        _pairing = new BrokerPairingSession(_brokerUrl);
        _pairing.CodeReceived += code => Dispatcher.Invoke(() =>
        {
            CodeText.Text = code;
            CopyButton.IsEnabled = true;
        });
        _pairing.StatusChanged += s => Dispatcher.Invoke(() => StatusText.Text = s);
        _pairing.FpsUpdated += OnFpsUpdated;
        _pairing.SessionEnded += () => Dispatcher.Invoke(() =>
        {
            StatusText.Text = "Session ended. Exit and relaunch Client for a new code.";
            FpsText.Text = "";
        });

        try
        {
            await _pairing.RunAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"Broker error: {ex.Message}");
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (CodeText.Text.Length == 4 && CodeText.Text.All(char.IsDigit))
            Clipboard.SetText(CodeText.Text);
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void MainWindow_Closed(object? sender, EventArgs e)
    {
        _cts?.Cancel();
        if (_pairing is not null) await _pairing.DisposeAsync();
        if (_lanServer is not null) await _lanServer.DisposeAsync();
        if (_discovery is not null) await _discovery.DisposeAsync();
        _cts?.Dispose();
    }
}
