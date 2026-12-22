using System.Windows;
using BzLink.Protocol;

namespace BzLink.Client;

public partial class MainWindow : Window
{
    private readonly int _sessionPort;
    private CancellationTokenSource? _cts;
    private SessionServer? _lanServer;
    private DiscoveryResponder? _discovery;
    private string? _primaryAddress;

    public MainWindow(int sessionPort)
    {
        _sessionPort = sessionPort;
        InitializeComponent();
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
            _lanServer.FpsUpdated += OnFpsUpdated;
            _lanServer.StatusChanged += s => Dispatcher.Invoke(() =>
            {
                StatusText.Text = s;
                if (s.StartsWith("Listening", StringComparison.OrdinalIgnoreCase)
                    || s.StartsWith("Master disconnected", StringComparison.OrdinalIgnoreCase))
                    FpsText.Text = "";
            });
            await _discovery.StartAsync(_cts.Token);
            await _lanServer.StartAsync(_cts.Token);
            StatusText.Text = $"Listening on port {_sessionPort} for LAN / Tailscale.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"LAN start failed: {ex.Message}";
        }
    }

    private void RefreshAddresses()
    {
        var addrs = LocalAddresses.FormatForDisplay(_sessionPort);
        if (addrs.Count == 0)
        {
            _primaryAddress = null;
            AddressesText.Text = $"Waiting for a non-loopback IPv4…\nUse this PC on port {_sessionPort}.";
            CopyAddressButton.IsEnabled = false;
            return;
        }

        AddressesText.Text = string.Join("\n", addrs);
        // Prefer a REMOTE (Tailscale 100.x) line when present; otherwise first address host.
        var preferred = addrs.FirstOrDefault(a => a.Contains("(REMOTE)", StringComparison.OrdinalIgnoreCase))
                        ?? addrs[0];
        var host = preferred.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        _primaryAddress = string.IsNullOrEmpty(host) ? null : $"{host}:{_sessionPort}";
        CopyAddressButton.IsEnabled = _primaryAddress is not null;
    }

    private void OnFpsUpdated(double fps) =>
        Dispatcher.Invoke(() => FpsText.Text = $"{fps:0.#} FPS");

    private void CopyAddressButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_primaryAddress))
            Clipboard.SetText(_primaryAddress);
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void MainWindow_Closed(object? sender, EventArgs e)
    {
        _cts?.Cancel();
        if (_lanServer is not null) await _lanServer.DisposeAsync();
        if (_discovery is not null) await _discovery.DisposeAsync();
        _cts?.Dispose();
    }
}
