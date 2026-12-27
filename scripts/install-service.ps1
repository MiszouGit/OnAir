#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Builds and installs (or upgrades) the OnAir service and the OnAir Settings app.
.DESCRIPTION
    - Publishes the service to <InstallDir>\Service and the settings app to <InstallDir>\Config
    - Registers the "OnAir" Windows service (LocalSystem, delayed auto-start, restart on failure)
    - Creates %ProgramData%\OnAir, which only the service and administrators can change, and a Settings folder
      inside it that local users can write to, so the settings app can save without elevation
    - Moves settings from older versions into that folder, dropping the sign-in token they saved unencrypted
    - Adds an "OnAir Settings" Start menu shortcut
    Run it again after code changes to upgrade in place.
#>
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'OnAir')
)

$ErrorActionPreference = 'Stop'

# Replaces a folder's owner and permissions outright, so nothing granted earlier (or by whoever created it) survives.
function Set-FolderSecurity([string]$Path, [string]$Sddl) {
    New-Item -ItemType Directory -Force $Path | Out-Null
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "$Path is a link to another folder. Remove it and run this script again."
    }
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetSecurityDescriptorSddlForm($Sddl)
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# Older versions kept everything in the data folder itself, with the token unencrypted.
function Move-OldSettings([string]$DataDir, [string]$SettingsDir) {
    foreach ($name in 'settings.json', 'devices.json') {
        $old = Join-Path $DataDir $name
        $new = Join-Path $SettingsDir $name
        $item = Get-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
        if (-not $item) { continue }
        $isLink = $item.Attributes -band [IO.FileAttributes]::ReparsePoint
        if (-not $isLink -and -not (Test-Path -LiteralPath $new)) {
            $json = [IO.File]::ReadAllText($old)
            if ($name -eq 'settings.json') {
                $settings = $json | ConvertFrom-Json
                $settings.PSObject.Properties.Remove('token')
                $json = $settings | ConvertTo-Json -Depth 10
            }
            [IO.File]::WriteAllText($new, $json)
        }
        Remove-Item -LiteralPath $old -Force
    }
    # The service writes a new status file when it starts.
    foreach ($name in 'status.json', 'status.json.tmp', 'settings.json.tmp', 'devices.json.tmp') {
        Remove-Item -LiteralPath (Join-Path $DataDir $name) -Force -ErrorAction SilentlyContinue
    }
}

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
$settingsDir = Join-Path $dataDir 'Settings'
# Both: owned by Administrators, no inherited permissions, full control for SYSTEM and Administrators.
$adminOnly = 'O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)'
# Data folder: Users can only read. The service writes here as LocalSystem, so users must not be able to plant links in it.
Set-FolderSecurity $dataDir "$adminOnly(A;OICI;0x1200a9;;;BU)"
# Settings folder: Users can add files and modify the files in it, but not delete or rename the folder itself.
Set-FolderSecurity $settingsDir "$adminOnly(A;;0x1200af;;;BU)(A;OICIIO;0x1301bf;;;BU)"
Move-OldSettings $dataDir $settingsDir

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
