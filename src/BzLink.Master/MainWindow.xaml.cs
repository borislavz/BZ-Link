using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BzLink.Protocol;

namespace BzLink.Master;

public partial class MainWindow : Window
{
    private static readonly double[] ZoomSteps =
    {
        0.25, 0.33, 0.5, 0.67, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 4.0
    };

    private readonly ObservableCollection<ClientListItem> _clients = new();
    private RemoteSession? _session;
    private bool _connected;
    private enum ActiveTransfer { None, Upload, Download }
    private ActiveTransfer _activeTransfer;
    private CancellationTokenSource? _transferCts;
    private bool _listCollapsed;
    private BitmapSource? _pendingFrame;
    private int _frameUiPosted;
    private bool _fitZoom = true;
    private double _zoomFactor = 1.0;
    private double _appliedScale = 1.0;
    private int _lastSrcW;
    private int _lastSrcH;

    public MainWindow()
    {
        InitializeComponent();
        ClientList.ItemsSource = _clients;
        VersionText.Text = AppVersion.Display;
        UpdateZoomLabel();
        // Fresh default is Tailscale prefix; caret after "100." so the user types the rest.
        if (string.IsNullOrWhiteSpace(HostBox.Text) || HostBox.Text == "100.")
            HostBox.Text = "100.";
        Loaded += async (_, _) =>
        {
            if (HostBox.Text == "100.")
            {
                HostBox.Focus();
                HostBox.CaretIndex = HostBox.Text.Length;
            }
            await RefreshClientsAsync();
            ApplyZoom();
        };
    }

    private void HostBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (HostBox.Text == "100.")
            HostBox.CaretIndex = HostBox.Text.Length;
    }

    private void ToggleListButton_Click(object sender, RoutedEventArgs e)
    {
        _listCollapsed = !_listCollapsed;
        if (_listCollapsed)
        {
            ListColumn.Width = new GridLength(0);
            SpacerColumn.Width = new GridLength(0);
            ClientListPanel.Visibility = Visibility.Collapsed;
            ToggleListButton.Content = "Show Clients";
        }
        else
        {
            ListColumn.Width = new GridLength(260);
            SpacerColumn.Width = new GridLength(12);
            ClientListPanel.Visibility = Visibility.Visible;
            ToggleListButton.Content = "Hide Clients";
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshClientsAsync();

    private async Task RefreshClientsAsync()
    {
        StatusText.Text = "Scanning LAN…";
        RefreshButton.IsEnabled = false;
        try
        {
            var found = await Discovery.DiscoverAsync(TimeSpan.FromSeconds(2));
            _clients.Clear();
            foreach (var c in found.OrderBy(x => x.MachineName, StringComparer.OrdinalIgnoreCase))
                _clients.Add(new ClientListItem(c));

            StatusText.Text = _clients.Count == 0
                ? "No clients found (UDP broadcast). Same LAN + Client firewall? Or type Tailscale/LAN IP in Host (port 19500) → Connect."
                : $"Found {_clients.Count} client(s). Double-click or select and Connect.";

        }
        catch (Exception ex)
        {
            StatusText.Text = $"Discovery failed: {ex.Message}";
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClientList.SelectedItem is ClientListItem item)
        {
            HostBox.Text = item.Client.Address.ToString();
            PortBox.Text = item.Client.SessionPort.ToString();
        }

        await ConnectAsync(HostBox.Text.Trim(), PortBox.Text.Trim());
    }

    private async void ClientList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ClientList.SelectedItem is not ClientListItem item)
            return;
        HostBox.Text = item.Client.Address.ToString();
        PortBox.Text = item.Client.SessionPort.ToString();
        await ConnectAsync(item.Client.Address.ToString(), item.Client.SessionPort.ToString());
    }

    private async Task ConnectAsync(string host, string portText)
    {
        string resolvedHost;
        int port;
        try
        {
            (resolvedHost, port) = DirectEndpoint.Parse(host, portText);
            HostBox.Text = resolvedHost;
            PortBox.Text = port.ToString();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            return;
        }

        SetConnectedUi(connecting: true);
        try
        {
            await DisposeSessionAsync();
            _session = new RemoteSession();
            WireSession(_session);

            _session.PreferredQuality = SelectedQuality();
            await _session.ConnectAsync(resolvedHost, port);
            _connected = true;
            SetConnectedUi(connecting: false);
            RemoteImage.Focus();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Connect failed: {ex.Message}";
            await DisposeSessionAsync();
            _connected = false;
            SetConnectedUi(connecting: false);
        }
    }

    private StreamQuality SelectedQuality()
    {
        if (QualityBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            if (string.Equals(tag, "best", StringComparison.OrdinalIgnoreCase))
                return StreamQuality.Best;
            if (string.Equals(tag, "good", StringComparison.OrdinalIgnoreCase))
                return StreamQuality.Good;
        }

        return StreamQuality.Better;
    }

    private async void QualityBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_connected || _session is null || !IsLoaded)
            return;

        var quality = SelectedQuality();
        try
        {
            await _session.SendSetQualityAsync(quality);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Quality switch failed: {ex.Message}";
        }
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await DisposeSessionAsync();
        _connected = false;
        SetConnectedUi(connecting: false);
        RemoteImage.Source = null;
        StatusText.Text = "Disconnected.";
    }

    private void WireSession(RemoteSession session)
    {
        session.FrameReceived += OnFrame;
        session.StatusChanged += s => Dispatcher.Invoke(() => StatusText.Text = s);
        session.ClipboardReceived += text => Dispatcher.Invoke(() =>
        {
            try
            {
                if (string.IsNullOrEmpty(text))
                    Clipboard.Clear();
                else
                    Clipboard.SetText(text);
                StatusText.Text = "Clipboard received from Client.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Clipboard set failed: {ex.Message}";
            }
        });
        session.Disconnected += () => Dispatcher.Invoke(() =>
        {
            _connected = false;
            SetConnectedUi(connecting: false);
            RemoteImage.Source = null;
        });
    }

    /// <summary>
    /// Never block the receive/decode thread on the UI dispatcher (sync Invoke was a major
    /// source of session stall when Task Scheduler kept frames large and frequent).
    /// Keep only the latest frame if the UI is still painting.
    /// </summary>
    private void OnFrame(BitmapSource image)
    {
        Volatile.Write(ref _pendingFrame, image);
        if (Interlocked.CompareExchange(ref _frameUiPosted, 1, 0) != 0)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                while (true)
                {
                    var img = Interlocked.Exchange(ref _pendingFrame, null);
                    if (img is not null)
                    {
                        RemoteImage.Source = img;
                        var sw = (int)img.PixelWidth;
                        var sh = (int)img.PixelHeight;
                        if (sw != _lastSrcW || sh != _lastSrcH || _fitZoom)
                            ApplyZoom();
                    }

                    Interlocked.Exchange(ref _frameUiPosted, 0);
                    _session?.NotifyFramePresented();

                    // Another frame arrived after we cleared the posted flag — schedule again.
                    if (Volatile.Read(ref _pendingFrame) is null)
                        break;
                    if (Interlocked.CompareExchange(ref _frameUiPosted, 1, 0) != 0)
                        break;
                }
            }
            catch
            {
                Interlocked.Exchange(ref _frameUiPosted, 0);
                _session?.NotifyFramePresented();
                throw;
            }
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private async void ClipToRemote_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_connected) return;
        try
        {
            var text = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
            await _session.SendClipboardAsync(text);
            StatusText.Text = "Clipboard sent to Client.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Clipboard send failed: {ex.Message}";
        }
    }

    private async void ClipFromRemote_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_connected) return;
        try
        {
            await _session.RequestClipboardAsync();
            StatusText.Text = "Requested Client clipboard…";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Clipboard request failed: {ex.Message}";
        }
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_connected) return;
        if (_activeTransfer == ActiveTransfer.Upload)
        {
            CancelActiveTransfer();
            return;
        }
        if (_activeTransfer != ActiveTransfer.None) return;

        string? path = Environment.GetEnvironmentVariable("BZLINK_PROOF_UPLOAD_FILE");
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "BZ Link — upload file to Client Desktop",
                CheckFileExists = true,
                Multiselect = false,
            };
            if (dlg.ShowDialog(this) != true)
                return;
            path = dlg.FileName;
        }

        BeginTransferUi(ActiveTransfer.Upload);
        try
        {
            StatusText.Text = $"Uploading {System.IO.Path.GetFileName(path)}…";
            await _session.UploadFileAsync(path, _transferCts!.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Upload cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Upload failed: {ex.Message}";
        }
        finally
        {
            EndTransferUi();
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_connected) return;
        if (_activeTransfer == ActiveTransfer.Download)
        {
            CancelActiveTransfer();
            return;
        }
        if (_activeTransfer != ActiveTransfer.None) return;

        BeginTransferUi(ActiveTransfer.Download);
        try
        {
            await _session.RequestDownloadAsync(_transferCts!.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Download cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Download failed: {ex.Message}";
        }
        finally
        {
            EndTransferUi();
        }
    }

    private void BeginTransferUi(ActiveTransfer kind)
    {
        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        _activeTransfer = kind;
        if (kind == ActiveTransfer.Upload)
        {
            UploadButton.Content = "CANCEL";
            UploadButton.ToolTip = "Cancel the upload in progress";
            UploadButton.IsEnabled = true;
            DownloadButton.IsEnabled = false;
        }
        else
        {
            DownloadButton.Content = "CANCEL";
            DownloadButton.ToolTip = "Cancel the download in progress";
            DownloadButton.IsEnabled = true;
            UploadButton.IsEnabled = false;
        }
    }

    private void EndTransferUi()
    {
        _activeTransfer = ActiveTransfer.None;
        _transferCts?.Dispose();
        _transferCts = null;
        UploadButton.Content = "Upload";
        UploadButton.ToolTip = "Upload: send one local file to Client Desktop";
        DownloadButton.Content = "Download";
        DownloadButton.ToolTip = "Download: Client picks a file; save to Master Downloads";
        UploadButton.IsEnabled = _connected;
        DownloadButton.IsEnabled = _connected;
    }

    private void CancelActiveTransfer()
    {
        _transferCts?.Cancel();
        _session?.CancelFileTransfer();
    }

    private void SetConnectedUi(bool connecting)
    {
        var idle = !_connected && !connecting;
        ConnectButton.IsEnabled = idle;
        HostBox.IsEnabled = idle;
        PortBox.IsEnabled = idle;
        QualityBox.IsEnabled = !connecting; // allow mid-session quality changes
        DisconnectButton.IsEnabled = _connected || connecting;
        RefreshButton.IsEnabled = idle;
        ClipToRemoteButton.IsEnabled = _connected;
        ClipFromRemoteButton.IsEnabled = _connected;
        if (_activeTransfer == ActiveTransfer.None)
        {
            UploadButton.Content = "Upload";
            DownloadButton.Content = "Download";
            UploadButton.IsEnabled = _connected;
            DownloadButton.IsEnabled = _connected;
        }
    }

    private async Task DisposeSessionAsync()
    {
        if (_session is null) return;
        var s = _session;
        _session = null;
        await s.DisposeAsync();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => StepZoom(+1);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => StepZoom(-1);

    private void ZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _fitZoom = false;
        _zoomFactor = 1.0;
        ApplyZoom();
    }

    private void ZoomFit_Click(object sender, RoutedEventArgs e)
    {
        _fitZoom = true;
        ApplyZoom();
    }

    private void RemoteScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fitZoom)
            ApplyZoom();
    }

    private void RemoteScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;

        e.Handled = true;
        StepZoom(e.Delta > 0 ? +1 : -1);
    }

    private void StepZoom(int direction)
    {
        var current = _fitZoom ? _appliedScale : _zoomFactor;
        double next;
        if (direction > 0)
        {
            next = ZoomSteps.FirstOrDefault(z => z > current + 0.001);
            if (next <= 0)
                next = ZoomSteps[^1];
        }
        else
        {
            next = ZoomSteps.LastOrDefault(z => z < current - 0.001);
            if (next <= 0)
                next = ZoomSteps[0];
        }

        _fitZoom = false;
        _zoomFactor = next;
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        if (RemoteImage.Source is null)
        {
            UpdateZoomLabel();
            return;
        }

        var srcW = RemoteImage.Source.Width;
        var srcH = RemoteImage.Source.Height;
        if (srcW <= 0 || srcH <= 0)
            return;

        _lastSrcW = (int)srcW;
        _lastSrcH = (int)srcH;

        double scale;
        if (_fitZoom)
        {
            var vw = RemoteScroll.ViewportWidth;
            var vh = RemoteScroll.ViewportHeight;
            if (vw <= 0 || vh <= 0)
            {
                vw = RemoteScroll.ActualWidth;
                vh = RemoteScroll.ActualHeight;
            }
            if (vw <= 0 || vh <= 0)
                return;
            scale = Math.Min(vw / srcW, vh / srcH);
            // Leave a tiny margin so scrollbars stay hidden while fitting.
            scale = Math.Max(0.05, scale * 0.998);
        }
        else
        {
            scale = Math.Clamp(_zoomFactor, ZoomSteps[0], ZoomSteps[^1]);
            _zoomFactor = scale;
        }

        _appliedScale = scale;
        RemoteImage.Width = srcW * scale;
        RemoteImage.Height = srcH * scale;
        UpdateZoomLabel();
    }

    private void UpdateZoomLabel()
    {
        if (ZoomLabelButton is null)
            return;
        var pct = (int)Math.Round((_fitZoom ? _appliedScale : _zoomFactor) * 100);
        ZoomLabelButton.Content = _fitZoom ? $"Fit {pct}%" : $"{pct}%";
        ZoomLabelButton.ToolTip = _fitZoom
            ? "Fit to window. Click to reset to 100%."
            : "Current zoom. Click to reset to 100%.";
    }

    private bool TryMapPointer(MouseEventArgs e, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (_session is null || !_connected || RemoteImage.Source is null)
            return false;

        var pos = e.GetPosition(RemoteImage);
        var srcW = RemoteImage.Source.Width;
        var srcH = RemoteImage.Source.Height;
        if (srcW <= 0 || srcH <= 0)
            return false;

        var viewW = RemoteImage.ActualWidth;
        var viewH = RemoteImage.ActualHeight;
        if (viewW <= 0 || viewH <= 0)
            return false;

        // Image is sized to the zoomed bitmap (Stretch=Fill), so no letterbox offset.
        var localX = pos.X / viewW * srcW;
        var localY = pos.Y / viewH * srcH;
        if (localX < 0 || localY < 0 || localX > srcW || localY > srcH)
            return false;

        x = (int)(localX / srcW * _session.ScreenWidth);
        y = (int)(localY / srcH * _session.ScreenHeight);
        x = Math.Clamp(x, 0, Math.Max(0, _session.ScreenWidth - 1));
        y = Math.Clamp(y, 0, Math.Max(0, _session.ScreenHeight - 1));
        return true;
    }

    private async void RemoteImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!TryMapPointer(e, out var x, out var y) || _session is null) return;
        try { await _session.SendMouseMoveAsync(x, y); }
        catch { /* ignore transient send errors */ }
    }

    private async void RemoteImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        RemoteImage.CaptureMouse();
        RemoteImage.Focus();
        if (!TryMapPointer(e, out var x, out var y) || _session is null) return;
        try { await _session.SendMouseButtonAsync(x, y, MouseButtonKind.Left, true); }
        catch { /* ignore */ }
    }

    private async void RemoteImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        RemoteImage.ReleaseMouseCapture();
        if (!TryMapPointer(e, out var x, out var y) || _session is null) return;
        try { await _session.SendMouseButtonAsync(x, y, MouseButtonKind.Left, false); }
        catch { /* ignore */ }
    }

    private async void RemoteImage_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!TryMapPointer(e, out var x, out var y) || _session is null) return;
        try { await _session.SendMouseButtonAsync(x, y, MouseButtonKind.Right, true); }
        catch { /* ignore */ }
    }

    private async void RemoteImage_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!TryMapPointer(e, out var x, out var y) || _session is null) return;
        try { await _session.SendMouseButtonAsync(x, y, MouseButtonKind.Right, false); }
        catch { /* ignore */ }
    }

    private async void RemoteImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Ctrl+wheel is handled by RemoteScroll_PreviewMouseWheel for view zoom.
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            return;
        if (!TryMapPointer(e, out var x, out var y) || _session is null) return;
        try { await _session.SendMouseWheelAsync(x, y, e.Delta); }
        catch { /* ignore */ }
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (!_connected || _session is null) return;
        e.Handled = true;
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key);
        try { await _session.SendKeyAsync(vk, true); }
        catch { /* ignore */ }
    }

    private async void Window_KeyUp(object sender, KeyEventArgs e)
    {
        if (!_connected || _session is null) return;
        e.Handled = true;
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key);
        try { await _session.SendKeyAsync(vk, false); }
        catch { /* ignore */ }
    }

    protected override async void OnClosed(EventArgs e)
    {
        await DisposeSessionAsync();
        base.OnClosed(e);
    }

    private sealed class ClientListItem
    {
        public ClientListItem(DiscoveredClient client) => Client = client;
        public DiscoveredClient Client { get; }
        public string Display =>
            Client.Address.Equals(IPAddress.Loopback)
                ? $"{Client.MachineName} (localhost:{Client.SessionPort})"
                : $"{Client.MachineName} ({Client.Address}:{Client.SessionPort})";
    }
}
