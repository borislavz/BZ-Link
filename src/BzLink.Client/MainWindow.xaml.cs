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

        RefreshAddresses();

        try
        {
            _discovery = new DiscoveryResponder(_sessionPort);
            _lanServer = new SessionServer(_sessionPort);
            await _discovery.StartAsync(_cts.Token);
            await _lanServer.StartAsync(_cts.Token);
            _lanServer.FpsUpdated += OnFpsUpdated;
            StatusText.Text = "Listening for LAN / Tailscale. Registering pairing code…";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"LAN start warning: {ex.Message}";
        }

        _ = RunPairingAsync();
    }

    private void RefreshAddresses()
    {
        var addrs = LocalAddresses.FormatForDisplay(_sessionPort);
        AddressesText.Text = addrs.Count == 0
            ? $"Direct connect: this PC on port {_sessionPort} (no non-loopback IPv4 yet)."
            : "Direct / Tailscale:\n" + string.Join("\n", addrs);
    }

    private void OnFpsUpdated(double fps) =>
        Dispatcher.Invoke(() => FpsText.Text = $"{fps:0.#} FPS");

    private async Task RunPairingAsync()
    {
        if (_cts is null) return;

        // Keep requesting a fresh pairing code after session end or broker drops
        // so an assist visit does not require relaunching Client.
        while (!_cts.IsCancellationRequested)
        {
            var pairing = new BrokerPairingSession(_brokerUrl);
            _pairing = pairing;
            pairing.CodeReceived += code => Dispatcher.Invoke(() =>
            {
                CodeText.Text = code;
                CopyButton.IsEnabled = true;
            });
            pairing.StatusChanged += s => Dispatcher.Invoke(() => StatusText.Text = s);
            pairing.FpsUpdated += OnFpsUpdated;
            pairing.SessionEnded += reason => Dispatcher.Invoke(() =>
            {
                var detail = string.IsNullOrWhiteSpace(reason) ? "Session ended." : reason.Trim();
                StatusText.Text = detail.EndsWith('.')
                    ? $"{detail} Requesting a new code…"
                    : $"{detail}. Requesting a new code…";
                FpsText.Text = "";
                CopyButton.IsEnabled = false;
                CodeText.Text = "————";
            });

            try
            {
                await pairing.RunAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => StatusText.Text = $"Broker error: {ex.Message}. Retrying…");
            }
            finally
            {
                await pairing.DisposeAsync();
                if (ReferenceEquals(_pairing, pairing))
                    _pairing = null;
            }

            if (_cts.IsCancellationRequested)
                break;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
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
