<#
.SYNOPSIS
Stops the P2PShare Windows service and removes its registration.

.DESCRIPTION
The undo of install-service.ps1; the installer's uninstaller runs it too. The data folder (the
search index, settings and token) and anything downloaded are left where they are. Run it from an
administrator PowerShell. Doing nothing is success when no service is registered.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$name = 'P2PShare'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an administrator PowerShell.'
}

$service = Get-Service -Name $name -ErrorAction SilentlyContinue
if (-not $service) {
    Write-Host "No $name service is registered."
    return
}

$dataDirectory = $null
$environment = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -Name Environment -ErrorAction SilentlyContinue).Environment
foreach ($entry in @($environment)) {
    if ($entry -like 'P2PSHARE_HOME=*') { $dataDirectory = $entry.Substring('P2PSHARE_HOME='.Length) }
}

if ($service.Status -ne 'Stopped') { Stop-Service -Name $name -Force }
& sc.exe delete $name | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe delete returned $LASTEXITCODE." }

Write-Host "The $name service is stopped and removed."
if ($dataDirectory) { Write-Host "Its data is still in $dataDirectory; delete that folder to remove it." }
