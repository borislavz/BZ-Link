# Capture Windows Master Upload button labeled CANCEL during an in-progress upload.
# Requires: Client listening on 127.0.0.1:19500
# Env: BZLINK_PROOF_UPLOAD_FILE (large file), BZLINK_PROOF_SLOW_TRANSFER=1
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

$masterExe = "C:\develop\BZ-Link\publish\Master\BzLink.Master.exe"
$uploadFile = if ($env:BZLINK_PROOF_UPLOAD_FILE) { $env:BZLINK_PROOF_UPLOAD_FILE } else {
    "C:\Users\bobby\AppData\Local\Temp\bzlink-proof-cancel\upload-big.bin"
}
$env:BZLINK_PROOF_UPLOAD_FILE = $uploadFile
if (-not $env:BZLINK_PROOF_SLOW_TRANSFER) { $env:BZLINK_PROOF_SLOW_TRANSFER = "1" }

$outPng = if ($args.Count -gt 0 -and $args[0]) { $args[0] } else {
    "C:\Users\bobby\AppData\Local\Temp\bzlink-proof-cancel\windows-master-upload-cancel.png"
}

$drawingAsm = [System.Drawing.Bitmap].Assembly.Location
Add-Type -ReferencedAssemblies @($drawingAsm) -TypeDefinition @"
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
public static class WinCaptureCancel {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, int nFlags);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public static void Save(IntPtr hwnd, string path) {
    RECT r; GetWindowRect(hwnd, out r);
    int w = Math.Max(1, r.Right - r.Left);
    int h = Math.Max(1, r.Bottom - r.Top);
    using (var bmp = new Bitmap(w, h))
    using (var g = Graphics.FromImage(bmp)) {
      IntPtr hdc = g.GetHdc();
      PrintWindow(hwnd, hdc, 2);
      g.ReleaseHdc(hdc);
      bmp.Save(path, ImageFormat.Png);
    }
  }
  public static void Foreground(IntPtr h) { SetForegroundWindow(h); }
}
"@

function Get-MasterWindow {
    foreach ($p in (Get-Process -Name "BzLink.Master" -ErrorAction SilentlyContinue)) {
        if ($p.MainWindowHandle -ne [IntPtr]::Zero) { return $p }
    }
    return $null
}

function Find-ByAutoId($root, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-ByName($root, [string]$name) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Set-EditValue($edit, [string]$value) {
    $vp = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $vp.SetValue($value)
}

$dir = Split-Path $uploadFile
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
if (-not (Test-Path $uploadFile) -or ((Get-Item $uploadFile).Length -lt 8MB)) {
    Write-Host "Creating proof upload file ($uploadFile)…"
    $fs = [System.IO.File]::Open($uploadFile, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
    try {
        $buf = New-Object byte[] (1024 * 1024)
        for ($i = 0; $i -lt 12; $i++) { $fs.Write($buf, 0, $buf.Length) }
    } finally { $fs.Dispose() }
}

$outDir = Split-Path $outPng
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

Write-Host "PROOF_UPLOAD_FILE=$uploadFile"
Write-Host "PROOF_SLOW=$($env:BZLINK_PROOF_SLOW_TRANSFER)"

Get-Process -Name "BzLink.Master" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $masterExe
$psi.WorkingDirectory = Split-Path $masterExe
$psi.UseShellExecute = $false
# Inherit env so Master sees BZLINK_PROOF_* vars
[void][System.Diagnostics.Process]::Start($psi)

$proc = $null
for ($i = 0; $i -lt 50; $i++) {
    $proc = Get-MasterWindow
    if ($proc) { break }
    Start-Sleep -Milliseconds 200
}
if (-not $proc) { throw "Master window did not appear." }
Start-Sleep -Seconds 2
[WinCaptureCancel]::Foreground($proc.MainWindowHandle)

$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
Set-EditValue (Find-ByAutoId $root "HostBox") "127.0.0.1"
Set-EditValue (Find-ByAutoId $root "PortBox") "19500"
Write-Host "Host/port set."

$connect = Find-ByName $root "Connect"
if (-not $connect) { $connect = Find-ByName $root "Connect direct" }
if (-not $connect) { throw "Connect button not found." }
$connect.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Write-Host "Connect clicked."

$upload = $null
for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 250
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $upload = Find-ByAutoId $root "UploadButton"
    if ($upload -and $upload.Current.IsEnabled) { break }
}
if (-not $upload -or -not $upload.Current.IsEnabled) { throw "Upload never enabled." }
Write-Host "Connected. Invoking Upload…"

$upload.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()

$captured = $null
$deadline = [datetime]::UtcNow.AddSeconds(90)
while ([datetime]::UtcNow -lt $deadline) {
    try {
        $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
        $btn = Find-ByAutoId $root "UploadButton"
        $name = if ($btn) { $btn.Current.Name } else { "" }
        if ($name -eq "CANCEL") {
            [WinCaptureCancel]::Save($proc.MainWindowHandle, $outPng)
            $captured = $name
            break
        }
    } catch {}
    Start-Sleep -Milliseconds 20
}

if (-not $captured) {
    [WinCaptureCancel]::Save($proc.MainWindowHandle, $outPng)
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $btn = Find-ByAutoId $root "UploadButton"
    Write-Host "UploadButton='$($btn.Current.Name)'"
    throw "Did not observe Upload button labeled CANCEL during transfer."
}

Write-Host "CAPTURED=$captured"
Write-Host "OUT=$outPng"
Get-Item $outPng | Format-List FullName, Length
