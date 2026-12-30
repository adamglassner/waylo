# Installs RingHawk Server as a Windows service that starts with Windows.
# Right-click → Run with PowerShell (it asks for administrator rights). Data: C:\ProgramData\RingHawk Server
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -File `"$PSCommandPath`""
    exit
}
$dest = Join-Path $env:ProgramFiles 'RingHawk Server'
$data = Join-Path $env:ProgramData 'RingHawk Server'
New-Item -ItemType Directory -Force $dest, $data | Out-Null
if (Get-Service RingHawkServer -ErrorAction SilentlyContinue) { Stop-Service RingHawkServer -Force; Start-Sleep 2 }
Copy-Item (Join-Path $PSScriptRoot 'RingHawkServer.exe') $dest -Force
Copy-Item (Join-Path $PSScriptRoot 'wwwroot') $dest -Recurse -Force
$settings = Join-Path $dest 'appsettings.json'
if (-not (Test-Path $settings)) {
    @{ RingHawk = @{ Port = 8590; DataFolder = $data } } | ConvertTo-Json | Set-Content $settings -Encoding UTF8
}
if (-not (Get-Service RingHawkServer -ErrorAction SilentlyContinue)) {
    sc.exe create RingHawkServer binPath= "`"$dest\RingHawkServer.exe`"" start= delayed-auto DisplayName= "RingHawk Server" | Out-Null
    sc.exe description RingHawkServer "Server for RingHawk chats and calls (web panel on port 8590)." | Out-Null
}
# Restart it if it stops unexpectedly (and when restarted from the web panel)
sc.exe failure RingHawkServer reset= 86400 actions= restart/3000/restart/3000/restart/10000 | Out-Null
sc.exe failureflag RingHawkServer 1 | Out-Null
if (-not (Get-NetFirewallRule -DisplayName 'RingHawk Server' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'RingHawk Server' -Direction Inbound -Protocol TCP -LocalPort 8590 -Action Allow -Profile Private,Domain | Out-Null
}
Start-Service RingHawkServer
Write-Host "RingHawk Server is installed and running. Opening the web panel..."
Start-Process 'http://localhost:8590'
