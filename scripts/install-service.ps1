#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Builds and installs (or upgrades) the OnAir service and the OnAir Settings app.
.DESCRIPTION
    - Publishes the service to <InstallDir>\Service and the settings app to <InstallDir>\Config
    - Registers the "OnAir" Windows service (LocalSystem, delayed auto-start, restart on failure)
    - Creates %ProgramData%\OnAir and lets local users write to it, so the settings app can save without elevation
    - Adds an "OnAir Settings" Start menu shortcut
    Run it again after code changes to upgrade in place.
#>
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'OnAir')
)

$ErrorActionPreference = 'Stop'
$serviceName = 'OnAir'
$root = Split-Path $PSScriptRoot -Parent

$existing = Get-Service $serviceName -ErrorAction SilentlyContinue
if ($existing -and $existing.Status -ne 'Stopped') {
    Write-Host "Stopping $serviceName..."
    Stop-Service $serviceName
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}

Write-Host 'Publishing...'
dotnet publish "$root\src\OnAir.Service\OnAir.Service.csproj" -c Release -o "$InstallDir\Service" --nologo -v quiet
if ($LASTEXITCODE) { throw 'Publishing the service failed.' }
dotnet publish "$root\src\OnAir.Config\OnAir.Config.csproj" -c Release -o "$InstallDir\Config" --nologo -v quiet
if ($LASTEXITCODE) { throw 'Publishing the settings app failed.' }

$dataDir = Join-Path $env:ProgramData 'OnAir'
New-Item -ItemType Directory -Force $dataDir | Out-Null
icacls $dataDir /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null   # BUILTIN\Users: Modify

$exe = Join-Path $InstallDir 'Service\OnAir.Service.exe'
if (-not $existing) {
    Write-Host "Registering $serviceName service..."
    New-Service -Name $serviceName -BinaryPathName "`"$exe`"" -DisplayName 'OnAir webcam light' `
        -Description 'Switches SmartLife devices on while the webcam is in use.' -StartupType Automatic | Out-Null
    sc.exe config $serviceName start= delayed-auto | Out-Null
    sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
}

Start-Service $serviceName

$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\OnAir Settings.lnk'
$link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
$link.TargetPath = Join-Path $InstallDir 'Config\OnAir.Config.exe'
$link.Save()

Write-Host "Done. Open 'OnAir Settings' from the Start menu to sign in and pick devices."
