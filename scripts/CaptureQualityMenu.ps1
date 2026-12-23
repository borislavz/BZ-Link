# Capture BzLink.Master quality ComboBox (Good/Better/Best) and connected status if possible.
$windowsBase = [Reflection.Assembly]::LoadWithPartialName("WindowsBase").Location
$uiaClient = [Reflection.Assembly]::LoadWithPartialName("UIAutomationClient").Location
$uiaTypes = [Reflection.Assembly]::LoadWithPartialName("UIAutomationTypes").Location
$drawing = [Reflection.Assembly]::LoadWithPartialName("System.Drawing").Location

$src = @"
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

public static class QualityMenuCapture {
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

  public static string CaptureDropdown(string masterExe, string outPng) {
    var psi = new ProcessStartInfo(masterExe) {
      WorkingDirectory = System.IO.Path.GetDirectoryName(masterExe)
    };
    var proc = Process.Start(psi);
    if (proc == null) return "FAIL start";
    try {
      for (int i = 0; i < 60 && proc.MainWindowHandle == IntPtr.Zero; i++) Thread.Sleep(200);
      if (proc.MainWindowHandle == IntPtr.Zero) return "FAIL no window";
      SetForegroundWindow(proc.MainWindowHandle);
      Thread.Sleep(1000);
      var root = AutomationElement.FromHandle(proc.MainWindowHandle);
      var combo = root.FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
      if (combo == null) return "FAIL no combobox";
      var name = combo.Current.Name ?? "";
      var expand = combo.GetCurrentPattern(ExpandCollapsePattern.Pattern) as ExpandCollapsePattern;
      expand.Expand();
      Thread.Sleep(900);

      RECT wr;
      GetWindowRect(proc.MainWindowHandle, out wr);
      int x = wr.Left, y = wr.Top, w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
      h = Math.Max(h, 360);
      using (var bmp = new Bitmap(w, h))
      using (var g = Graphics.FromImage(bmp)) {
        g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
        bmp.Save(outPng, ImageFormat.Png);
      }
      try { expand.Collapse(); } catch {}
      return "OK dropdown name='" + name + "' " + outPng;
    } finally {
      try { if (!proc.HasExited) proc.Kill(); } catch {}
    }
  }

  public static string CaptureConnected(string clientExe, string masterExe, string outPng) {
    Process client = null;
    Process master = null;
    try {
      client = Process.Start(new ProcessStartInfo(clientExe) {
        WorkingDirectory = System.IO.Path.GetDirectoryName(clientExe)
      });
      Thread.Sleep(2500);
      master = Process.Start(new ProcessStartInfo(masterExe) {
        WorkingDirectory = System.IO.Path.GetDirectoryName(masterExe)
      });
      for (int i = 0; i < 60 && (master == null || master.MainWindowHandle == IntPtr.Zero); i++) Thread.Sleep(200);
      if (master == null || master.MainWindowHandle == IntPtr.Zero) return "FAIL no master window";
      SetForegroundWindow(master.MainWindowHandle);
      Thread.Sleep(800);
      var root = AutomationElement.FromHandle(master.MainWindowHandle);

      // Host defaults to 100. — set to 127.0.0.1 for local proof.
      var edits = root.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
      if (edits.Count < 1) return "FAIL no edit boxes";
      var host = edits[0];
      var hostValue = host.GetCurrentPattern(ValuePattern.Pattern) as ValuePattern;
      hostValue.SetValue("127.0.0.1");
      Thread.Sleep(200);

      var connect = root.FindFirst(TreeScope.Descendants,
        new AndCondition(
          new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
          new PropertyCondition(AutomationElement.NameProperty, "Connect direct")));
      if (connect == null) return "FAIL no Connect direct";
      var inv = connect.GetCurrentPattern(InvokePattern.Pattern) as InvokePattern;
      inv.Invoke();

      // Wait for status to include codec + Mbps (or at least Connected).
      string status = "";
      for (int i = 0; i < 40; i++) {
        Thread.Sleep(500);
        var texts = root.FindAll(TreeScope.Descendants,
          new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        foreach (AutomationElement t in texts) {
          var n = t.Current.Name ?? "";
          if (n.Contains("Connected to") || n.Contains("codec")) {
            status = n;
            break;
          }
        }
        if (status.Contains("Mbps") || (status.Contains("codec") && status.Contains("FPS")))
          break;
      }

      RECT wr;
      GetWindowRect(master.MainWindowHandle, out wr);
      int x = wr.Left, y = wr.Top, w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
      using (var bmp = new Bitmap(w, h))
      using (var g = Graphics.FromImage(bmp)) {
        g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
        bmp.Save(outPng, ImageFormat.Png);
      }
      return "OK status='" + status + "' " + outPng;
    } finally {
      try { if (master != null && !master.HasExited) master.Kill(); } catch {}
      try { if (client != null && !client.HasExited) client.Kill(); } catch {}
    }
  }
}
"@

Add-Type -TypeDefinition $src -ReferencedAssemblies @($uiaClient, $uiaTypes, $drawing, $windowsBase)

$dropdown = [QualityMenuCapture]::CaptureDropdown(
  "C:\develop\BZ-Link\BzLink.Master.exe",
  "C:\develop\BZ-Link\proof-quality-menu.png"
)
Write-Output $dropdown

$connected = [QualityMenuCapture]::CaptureConnected(
  "C:\develop\BZ-Link\BzLink.Client.exe",
  "C:\develop\BZ-Link\BzLink.Master.exe",
  "C:\develop\BZ-Link\proof-quality-connected.png"
)
Write-Output $connected
