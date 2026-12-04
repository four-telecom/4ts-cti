<#
.SYNOPSIS
  Developer installation on a TEST machine (elevated). Not for production - use the MSI.
.DESCRIPTION
  Copies vodiacti.tsp to System32, installs the agent as service (LocalService) and registers
  the provider via lineAddProvider (vodia-tspsetup). -Remove reverses all steps.
#>
#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [string]$Extension = "",
    [switch]$Remove
)
$ErrorActionPreference = "Stop"
$installDir = Join-Path $env:ProgramFiles "4TS CTI"
$dataDir = Join-Path $env:ProgramData "VodiaCti"
$setup = Join-Path $installDir "vodia-tspsetup.exe"

if ($Remove) {
    if (Test-Path $setup) { & $setup remove }
    if (Get-Service VodiaCtiAgent -ErrorAction SilentlyContinue) {
        Stop-Service VodiaCtiAgent -ErrorAction SilentlyContinue
        sc.exe delete VodiaCtiAgent | Out-Null
    }
    # vodiacti.tsp may still be loaded by TapiSrv until the Telephony service restarts.
    Remove-Item (Join-Path $env:SystemRoot "System32\vodiacti.tsp") -ErrorAction SilentlyContinue
    Remove-Item $installDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Removed. Configuration and credentials in $dataDir were kept."
    return
}

if (-not $Extension) { throw "-Extension is required" }
New-Item -ItemType Directory -Force $installDir, (Join-Path $dataDir "logs") | Out-Null
Copy-Item (Join-Path $PublishDir "*.exe") $installDir -Force
Copy-Item (Join-Path $PublishDir "vodiacti.tsp") (Join-Path $env:SystemRoot "System32") -Force
icacls (Join-Path $dataDir "logs") /grant "*S-1-5-19:(OI)(CI)M" | Out-Null   # LOCAL SERVICE may write logs

icacls $dataDir /grant "*S-1-5-19:(OI)(CI)RX" | Out-Null               # LOCAL SERVICE may read config
if (-not (Get-Service VodiaCtiAgent -ErrorAction SilentlyContinue)) {
    $bin = "`"$installDir\vodia-cti-agent.exe`" --config `"$dataDir\config.json`""
    New-Service -Name VodiaCtiAgent -DisplayName "4TS CTI Agent" -StartupType Automatic -BinaryPathName $bin | Out-Null
    # PS 5.1 drops empty native arguments (sc.exe password= ""), so set the account via WMI instead.
    $svc = Get-CimInstance Win32_Service -Filter "Name='VodiaCtiAgent'"
    $r = Invoke-CimMethod -InputObject $svc -MethodName Change -Arguments @{ StartName = "NT AUTHORITY\LocalService"; StartPassword = "" }
    if ($r.ReturnValue -ne 0) { throw "setting service account failed (Win32_Service.Change = $($r.ReturnValue))" }
    sc.exe failure VodiaCtiAgent reset= 86400 actions= restart/10000/restart/10000/restart/10000 | Out-Null
}
& $setup install --extension $Extension --config-tool "$installDir\vodia-cti.exe"
if ($LASTEXITCODE) { throw "TSP registration failed (vodia-tspsetup exit $LASTEXITCODE)" }
Write-Host "Next: vodia-cti config init ... ; vodia-cti credentials set ; Start-Service VodiaCtiAgent"
