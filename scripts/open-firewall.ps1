# Run elevated: right-click PowerShell -> Run as administrator, then:
#   Set-ExecutionPolicy -Scope Process Bypass; C:\develop\BZ-Link\scripts\open-firewall.ps1
$ErrorActionPreference = 'Stop'
netsh advfirewall firewall add rule name="BZ Link Client TCP 19500" dir=in action=allow protocol=TCP localport=19500 profile=any
netsh advfirewall firewall add rule name="BZ Link Client UDP 19501" dir=in action=allow protocol=UDP localport=19501 profile=any
Write-Host "Firewall rules added for BZ Link Client (TCP 19500, UDP 19501)."
