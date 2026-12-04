<#
.SYNOPSIS
  Builds all test installers into dist\:
    Windows  4TS-CTI-<v>-x64.msi                (WiX, needs VS 2022 C++ + Windows SDK)
    Linux    vodia-universal-cti_<v>_{amd64,arm64}.deb, vodia-universal-cti-<v>-1.{x86_64,aarch64}.rpm,
             vodia-universal-cti-<v>-linux-{x64,arm64}.tar.gz   (packaged in a debian:12 container, needs Docker)
    macOS    vodia-universal-cti-<v>-osx-{arm64,x64}.tar.gz      (per-user install script; .pkg via build-pkg.sh on a Mac)
#>
param(
    [string]$ArtifactsPath = "",
    [switch]$SkipWindows,
    [switch]$SkipUnix
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ($ArtifactsPath) { $env:VODIA_CTI_ARTIFACTS = $ArtifactsPath }
$out = if ($env:VODIA_CTI_ARTIFACTS) { $env:VODIA_CTI_ARTIFACTS } else { Join-Path $root "artifacts" }
# Docker Desktop cannot bind-mount 8.3 short paths: expand to the long form.
$out = (Get-Item -LiteralPath $out).FullName
[xml]$props = Get-Content (Join-Path $root "Directory.Build.props")
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force $dist | Out-Null

Push-Location $root
try {
    if (-not $SkipWindows) { & (Join-Path $PSScriptRoot "package-windows.ps1") }

    if (-not $SkipUnix) {
        foreach ($rid in "linux-x64", "linux-arm64", "osx-x64", "osx-arm64") {
            $payload = Join-Path $out "payload/$rid"
            if ([IO.Directory]::Exists($payload)) { [IO.Directory]::Delete($payload, $true) }
            New-Item -ItemType Directory -Force $payload | Out-Null
            foreach ($p in "agent/Vodia.Cti.Agent", "apps/Vodia.Cti.Cli") {
                $tmp = Join-Path $out ("publish/$rid/" + (Split-Path $p -Leaf))
                dotnet publish $p -c Release -r $rid --self-contained -p:DebugType=none -o $tmp
                if ($LASTEXITCODE) { throw "publish $p ($rid) failed" }
                Get-ChildItem $tmp -File | Where-Object { $_.Extension -eq "" } | Copy-Item -Destination $payload
            }
        }
        $script = 'apt-get update -qq >/dev/null && apt-get install -y -qq rpm >/dev/null && sh /src/scripts/package-unix.sh "$0" /payload /src /dist'
        # Windows PowerShell 5.1 turns native stderr output into errors; judge docker by its exit code only.
        $ErrorActionPreference = "Continue"
        docker pull -q debian:12 | Out-Null
        if ($LASTEXITCODE) { throw "docker pull debian:12 failed (is Docker Desktop running?)" }
        docker run --rm `
            --mount "type=bind,source=$root,target=/src,readonly" `
            --mount "type=bind,source=$(Join-Path $out 'payload'),target=/payload,readonly" `
            --mount "type=bind,source=$dist,target=/dist" `
            debian:12 sh -c $script $version
        if ($LASTEXITCODE) { throw "unix packaging failed" }
        $ErrorActionPreference = "Stop"
    }
    Get-ChildItem $dist | Format-Table Name, Length -AutoSize
} finally {
    Pop-Location
}
