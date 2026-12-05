<#
.SYNOPSIS
Registers the P2PShare engine as a Windows service and starts it.

.DESCRIPTION
What the installer's "Run the engine as a Windows service" option runs, and what to run by hand
from an unpacked release zip. Run it from an administrator PowerShell; running it again updates
the existing service.

It follows README "Running headless": an automatic service named P2PShare running
P2PShare.Service.exe, with P2PSHARE_HOME pointing at a data folder, because a service has no
normal user profile. It also:
  - lets only SYSTEM and Administrators into the data folder, because the token kept there
    (service-token) is full control of the service;
  - points downloads at the public Downloads folder when there is no settings.json yet, because
    the default (the service account's profile) is inside C:\Windows\System32;
  - restarts the service if it fails, like Restart=on-failure in the systemd unit.

The service listens on http://127.0.0.1:6980. Connect a window to it with
  P2PShare.Desktop.exe --connect http://127.0.0.1:6980 --token-file <a copy of service-token>
#>
[CmdletBinding()]
param(
    # The service executable. Default: the one next to this script.
    [string]$ServiceExe,
    # Settings, the search index and the token. Default: ProgramData\P2PShare.
    [string]$DataDirectory,
    # Used only when the data folder has no settings.json yet; change it later in Settings.
    # Default: the public Downloads folder, Downloads\P2PShare.
    [string]$DownloadsDirectory,
    # Register (or update) the service without starting it.
    [switch]$NoStart
)

$ErrorActionPreference = 'Stop'
$name = 'P2PShare'

# Defaults are filled in here, not in param(): Windows PowerShell 5.1 leaves $PSScriptRoot empty
# in parameter defaults when a script is run with -File.
if (-not $ServiceExe) { $ServiceExe = Join-Path $PSScriptRoot 'P2PShare.Service.exe' }
if (-not $DataDirectory) { $DataDirectory = Join-Path $env:ProgramData 'P2PShare' }
if (-not $DownloadsDirectory) { $DownloadsDirectory = Join-Path $env:PUBLIC 'Downloads\P2PShare' }

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an administrator PowerShell.'
}
$ServiceExe = (Resolve-Path -LiteralPath $ServiceExe).Path

# The data folder: SYSTEM and Administrators only (S-1-5-18, S-1-5-32-544), nothing inherited
# from ProgramData, where every user may read.
if (-not (Test-Path -LiteralPath $DataDirectory)) {
    New-Item -ItemType Directory -Path $DataDirectory | Out-Null
}
& icacls.exe $DataDirectory /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /T /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls could not restrict $DataDirectory (exit code $LASTEXITCODE)." }

$settingsPath = Join-Path $DataDirectory 'settings.json'
if (-not (Test-Path -LiteralPath $settingsPath)) {
    New-Item -ItemType Directory -Force -Path $DownloadsDirectory | Out-Null
    $json = @{ DownloadsDirectory = $DownloadsDirectory } | ConvertTo-Json
    [IO.File]::WriteAllText($settingsPath, $json)
}

$binaryPath = '"{0}"' -f $ServiceExe
$service = Get-Service -Name $name -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne 'Stopped') { Stop-Service -Name $name -Force }
    # Win32_Service.Change, because sc.exe config can't be handed a quoted path from PowerShell 5.1.
    $result = Get-CimInstance -ClassName Win32_Service -Filter "Name='$name'" |
        Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $binaryPath; StartMode = 'Automatic' }
    if ($result.ReturnValue -ne 0) { throw "Could not update the $name service (Win32_Service.Change returned $($result.ReturnValue))." }
} else {
    New-Service -Name $name -DisplayName 'P2PShare' -StartupType Automatic -BinaryPathName $binaryPath `
        -Description 'P2PShare headless engine: DHT search index, downloads and shares. Listens on 127.0.0.1:6980.' | Out-Null
}

# Where it keeps its data (a service doesn't have a normal user profile).
Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -Name Environment `
    -Type MultiString -Value @("P2PSHARE_HOME=$DataDirectory")

# Restart after a crash: after 5 s, 5 s, then a minute; the count resets after a day.
& sc.exe failure $name reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe failure returned $LASTEXITCODE." }

if (-not $NoStart) {
    Start-Service -Name $name
}

Write-Host "The $name service is registered$(if (-not $NoStart) { ' and running' }); it listens on http://127.0.0.1:6980."
Write-Host "Data folder (administrators only): $DataDirectory"
Write-Host "Its token, from an administrator PowerShell: Get-Content '$(Join-Path $DataDirectory 'service-token')'"
