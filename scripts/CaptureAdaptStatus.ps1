# Capture Master status showing adaptive quality (ceiling vs adapted) under constrained path.
# Master is started with BZLINK_PROOF_CONSTRAIN=1 so it reports a thin path to Client.
$ErrorActionPreference = "Stop"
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

public static class AdaptStatusCapture {
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

  static AutomationElement FindButton(AutomationElement root, params string[] names) {
    foreach (var name in names) {
      var el = root.FindFirst(TreeScope.Descendants,
        new AndCondition(
          new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
          new PropertyCondition(AutomationElement.NameProperty, name)));
      if (el != null) return el;
    }
    return null;
  }

  static string ReadStatus(AutomationElement root) {
    var texts = root.FindAll(TreeScope.Descendants,
      new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
    foreach (AutomationElement t in texts) {
      var n = t.Current.Name ?? "";
      if (n.Contains("Connected to") || n.Contains("adapt") || n.Contains("ceil") || n.Contains("codec"))
        return n;
    }
    return "";
  }

  public static string Capture(string clientExe, string masterExe, string outPng) {
    Process client = null;
    Process master = null;
    try {
      client = Process.Start(new ProcessStartInfo(clientExe) {
        WorkingDirectory = System.IO.Path.GetDirectoryName(clientExe)
      });
      Thread.Sleep(2800);

      // Env is set by the PowerShell host before this call.
      master = Process.Start(new ProcessStartInfo(masterExe) {
        WorkingDirectory = System.IO.Path.GetDirectoryName(masterExe),
        UseShellExecute = false
      });
      for (int i = 0; i < 60 && (master == null || master.MainWindowHandle == IntPtr.Zero); i++)
        Thread.Sleep(200);
      if (master == null || master.MainWindowHandle == IntPtr.Zero)
        return "FAIL no master window";

      SetForegroundWindow(master.MainWindowHandle);
      Thread.Sleep(800);
      var root = AutomationElement.FromHandle(master.MainWindowHandle);

      var edits = root.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
      if (edits.Count < 1) return "FAIL no edit boxes";
      var hostValue = edits[0].GetCurrentPattern(ValuePattern.Pattern) as ValuePattern;
      hostValue.SetValue("127.0.0.1");
      Thread.Sleep(200);

      var connect = FindButton(root, "Connect", "Connect direct");
      if (connect == null) return "FAIL no Connect button";
      (connect.GetCurrentPattern(InvokePattern.Pattern) as InvokePattern).Invoke();

      string status = "";
      for (int i = 0; i < 50; i++) {
        Thread.Sleep(500);
        status = ReadStatus(root);
        if (status.Contains("adapt") && status.Contains("Mbps"))
          break;
        if (i > 20 && status.Contains("ceil") && status.Contains("Mbps"))
          continue; // keep waiting for step-down
      }

      RECT wr;
      GetWindowRect(master.MainWindowHandle, out wr);
      int x = wr.Left, y = wr.Top, w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
      // Full window: status line with ceil/adapt + Mbps is at the bottom.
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

$env:BZLINK_PROOF_CONSTRAIN = "1"
try {
  $result = [AdaptStatusCapture]::Capture(
    "C:\develop\BZ-Link\BzLink.Client.exe",
    "C:\develop\BZ-Link\BzLink.Master.exe",
    "C:\develop\BZ-Link\proof-adapt-status.png"
  )
  Write-Output $result
} finally {
  Remove-Item Env:BZLINK_PROOF_CONSTRAIN -ErrorAction SilentlyContinue
}
