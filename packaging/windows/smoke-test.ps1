<#
.SYNOPSIS
Installs the Windows installer silently with the service option and checks what it set up, then
uninstalls it. For a throwaway CI machine: it changes the firewall and installs a service.

.DESCRIPTION
Checks the window and service files, the Start-menu shortcut, that the P2PShare service is
automatic, running and answering its API (and refusing a request without the token), that its data
folder is limited to SYSTEM and Administrators, that the window starts and stays open, and that
uninstalling removes the service and the files but keeps the data. The service's own traffic is
blocked in the firewall (loopback is not filtered), so it never reaches the public DHT.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Installer)

$ErrorActionPreference = 'Stop'
$app = Join-Path $env:ProgramFiles 'P2PShare'
$serviceExe = Join-Path $app 'service\P2PShare.Service.exe'
$data = Join-Path $env:ProgramData 'P2PShare'
$log = Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }) 'p2pshare-setup.log'

# Whatever fails, show what Setup logged; install-service.ps1's output is in there too.
trap {
    if (Test-Path $log) {
        Write-Host '== setup log'
        Get-Content $log | Select-Object -Last 150 | Write-Host
    }
    break
}

function Wait-Until([scriptblock]$Condition, [string]$What, [int]$Seconds = 60) {
    for ($i = 0; $i -lt $Seconds; $i++) {
        if (& $Condition) { return }
        Start-Sleep -Seconds 1
    }
    throw "Timed out waiting for: $What"
}

Set-NetFirewallProfile -All -Enabled True
foreach ($direction in 'Outbound', 'Inbound') {
    New-NetFirewallRule -DisplayName "p2pshare-smoke-test-$direction" -Direction $direction -Program $serviceExe -Action Block | Out-Null
}

Write-Host '== install'
$setup = Start-Process -FilePath $Installer -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=service', "/LOG=`"$log`"" -Wait -PassThru
if ($setup.ExitCode -ne 0) { throw "Setup exited with $($setup.ExitCode)." }

foreach ($path in "$app\P2PShare.Desktop.exe", $serviceExe, "$app\service\install-service.ps1",
                  "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\P2PShare.lnk") {
    if (-not (Test-Path $path)) { throw "Missing after install: $path" }
}

$service = Get-Service -Name P2PShare
if ($service.StartType -ne 'Automatic') { throw "The service starts $($service.StartType), not Automatic." }
Wait-Until { (Get-Service -Name P2PShare).Status -eq 'Running' } 'the service to run'
Wait-Until { Test-Path "$data\service-token" } 'the service token'
$token = (Get-Content "$data\service-token" -Raw).Trim()

Write-Host '== API'
$overview = $null
Wait-Until {
    try { $script:overview = Invoke-RestMethod http://127.0.0.1:6980/api/overview -Headers @{ Authorization = "Bearer $token" }; $true }
    catch { $false }
} 'the API to answer'
$overview.status | Format-List indexedTorrents, dhtState
$status = try { (Invoke-WebRequest http://127.0.0.1:6980/api/overview -UseBasicParsing).StatusCode } catch { [int]$_.Exception.Response.StatusCode }
if ($status -ne 401) { throw "Expected 401 without the token, got $status." }

$who = (Get-Acl $data).Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
$unexpected = $who | Where-Object { $_ -notin 'S-1-5-18', 'S-1-5-32-544' }
if ($unexpected) { throw "The data folder is open to more than SYSTEM and Administrators: $($unexpected -join ', ')" }
$settings = Get-Content "$data\settings.json" -Raw | ConvertFrom-Json
Write-Host "Service downloads go to $($settings.DownloadsDirectory)"

Write-Host '== window'
$window = Start-Process -FilePath "$app\P2PShare.Desktop.exe" -ArgumentList '--connect', 'http://127.0.0.1:9', '--token', 'smoke-test-token-not-real' -PassThru
Start-Sleep -Seconds 20
if ($window.HasExited) { throw "The window exited with $($window.ExitCode)." }
Stop-Process -Id $window.Id -Force

Write-Host '== uninstall'
Start-Process -FilePath "$app\unins000.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
Wait-Until { -not (Get-Service -Name P2PShare -ErrorAction SilentlyContinue) } 'the service to be removed'
Wait-Until { -not (Test-Path "$app\P2PShare.Desktop.exe") } 'the files to be removed'
if (-not (Test-Path "$data\service-token")) { throw 'Uninstalling removed the data folder.' }

Get-NetFirewallRule -DisplayName 'p2pshare-smoke-test-*' | Remove-NetFirewallRule
Write-Host "Windows smoke test passed: $Installer"
