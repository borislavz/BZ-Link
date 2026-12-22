# Capture Android Master status with transfer percent during proof upload.
$ErrorActionPreference = "Stop"
$adb = "C:\Users\bobby\AppData\Local\Android\Sdk\platform-tools\adb.exe"
$apk = "C:\develop\BZ-Link\BzLink.Master.apk"
$outPng = if ($args.Count -gt 0 -and $args[0]) { $args[0] } else {
    "C:\Users\bobby\AppData\Local\Temp\bzlink-proof-pct\android-master-transfer-percent.png"
}

if (-not (Get-NetTCPConnection -LocalPort 19500 -State Listen -ErrorAction SilentlyContinue)) {
    throw "Client not listening on 19500"
}

& $adb install -r $apk
if ($LASTEXITCODE -ne 0) { throw "adb install failed" }

& $adb shell am force-stop com.bzlink.master
Start-Sleep -Seconds 2
& $adb shell am force-stop com.bzlink.master
Start-Sleep -Seconds 1
& $adb logcat -c

# Cold start with proof extras (emulator → host loopback).
& $adb shell am start -W -n com.bzlink.master/.MainActivity `
  --es proof_host 10.0.2.2 `
  --es proof_port 19500 `
  --es proof_upload auto

$captured = $null
$deadline = [datetime]::UtcNow.AddSeconds(120)
while ([datetime]::UtcNow -lt $deadline) {
    Start-Sleep -Milliseconds 100
    $lines = & $adb logcat -d 2>$null | Select-String -Pattern "BzLinkProof"
    foreach ($line in $lines) {
        $t = $line.Line
        if ($t -match 'STATUS:(.+?\d+%)') {
            $captured = $Matches[1]
            break
        }
    }
    if ($captured) {
        & $adb shell screencap -p /sdcard/proof-pct.png
        & $adb pull /sdcard/proof-pct.png $outPng
        if ($LASTEXITCODE -ne 0) { throw "screencap pull failed" }
        break
    }
}

if (-not $captured) {
    & $adb shell uiautomator dump /sdcard/ui-proof.xml | Out-Null
    & $adb pull /sdcard/ui-proof.xml "C:\Users\bobby\AppData\Local\Temp\bzlink-proof-pct\android-ui-final.xml"
    & $adb shell screencap -p /sdcard/proof-pct.png
    & $adb pull /sdcard/proof-pct.png $outPng
    throw "Did not observe percent status on Android Master."
}

# Verify UI still shows a percent (or at least we captured during transfer)
& $adb shell uiautomator dump /sdcard/ui-proof.xml 2>$null | Out-Null
$xml = & $adb exec-out cat /sdcard/ui-proof.xml
$uiStatus = $null
if ($xml -match 'text="([^"]*%[^"]*)"') { $uiStatus = $Matches[1] }

Write-Host "CAPTURED_LOG=$captured"
Write-Host "UI_STATUS=$uiStatus"
Write-Host "OUT=$outPng"
Get-Item $outPng | Format-List FullName, Length

if (-not $uiStatus -or $uiStatus -notmatch '%') {
    Write-Host "WARN: screenshot may show completed status; log saw percent during transfer."
}
