<#
.SYNOPSIS
Builds the Windows installer (Inno Setup) from a publish made by packaging/publish.sh.

.EXAMPLE
pwsh packaging/windows/build-installer.ps1 -Rid win-x64 -Version 1.2.3
Writes artifacts/dist/p2pshare-1.2.3-win-x64-setup.exe. Needs Inno Setup 6
(choco install innosetup, or winget install JRSoftware.InnoSetup).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64')][string]$Rid,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    [string]$PublishDir = 'artifacts/publish',
    [string]$DistDir = 'artifacts/dist'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
Set-Location $repo

$source = (Resolve-Path (Join-Path $PublishDir $Rid)).Path
foreach ($exe in 'desktop\P2PShare.Desktop.exe', 'service\P2PShare.Service.exe') {
    if (-not (Test-Path (Join-Path $source $exe))) {
        throw "No $Rid publish in $PublishDir; run packaging/publish.sh $Rid $Version first."
    }
}
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
$dist = (Resolve-Path $DistDir).Path

$iscc = (Get-Command iscc.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
              "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
              "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'Inno Setup 6 is not installed (choco install innosetup, or winget install JRSoftware.InnoSetup).' }

$numeric = $Version -replace '-.*$', ''
$arch = $Rid -replace '^win-', ''
& $iscc /Qp "/DAppVersion=$Version" "/DNumericVersion=$numeric" "/DArch=$arch" "/DSourceDir=$source" "/DOutputDir=$dist" `
    (Join-Path $repo 'packaging\windows\p2pshare.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }
Get-Item (Join-Path $dist "p2pshare-$Version-win-$arch-setup.exe")
