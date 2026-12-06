#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes the OnAir service, the installed files and the Start menu shortcut.
    Settings in %ProgramData%\OnAir (including the encrypted password) are kept unless -RemoveSettings is passed.
#>
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'OnAir'),
    [switch]$RemoveSettings
)

$ErrorActionPreference = 'Stop'
$serviceName = 'OnAir'

$service = Get-Service $serviceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne 'Stopped') {
        # Stopping turns off any devices the service switched on.
        Stop-Service $serviceName
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    sc.exe delete $serviceName | Out-Null
}

Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\OnAir Settings.lnk') -ErrorAction SilentlyContinue
if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
if ($RemoveSettings) { Remove-Item (Join-Path $env:ProgramData 'OnAir') -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host 'OnAir removed.'
