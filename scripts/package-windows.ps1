<#
.SYNOPSIS
  Builds the Windows installer dist\4TS-CTI-<version>-x64.msi, signed if a code-signing certificate is configured.
.DESCRIPTION
  Requires: .NET 8 SDK, VS 2022 (or Build Tools) with C++ and Windows SDK, WiX v4 (dotnet tool restore).
  Use -ArtifactsPath with a short directory when the checkout path is deep (MAX_PATH).
  Code signing (docs/code-signing.md): the five programs are signed before they go into the MSI, then the MSI.
  Without a configured certificate the build is unsigned (Windows SmartScreen / Smart App Control may block it).
.EXAMPLE
  .\scripts\package-windows.ps1 -SignThumbprint 0123456789ABCDEF0123456789ABCDEF01234567
.EXAMPLE
  .\scripts\package-windows.ps1 -SignArtifactMetadata C:\signing\metadata.json -SignArtifactDlib C:\signing\bin\x64\Azure.CodeSigning.Dlib.dll
#>
param(
    [string]$Configuration = "Release",
    [string]$ArtifactsPath = "",
    # Output folder for MSI and PDF (default: dist). Test builds can go elsewhere.
    [string]$OutputPath = "",
    # Certificate in CurrentUser\My or LocalMachine\My (OV/EV certificate, also on a USB token).
    [string]$SignThumbprint = $env:VODIA_SIGN_THUMBPRINT,
    # Azure Artifact Signing: metadata.json (Endpoint, CodeSigningAccountName, CertificateProfileName) and the client dlib.
    [string]$SignArtifactMetadata = $env:VODIA_SIGN_ARTIFACT_METADATA,
    [string]$SignArtifactDlib = $env:VODIA_SIGN_ARTIFACT_DLIB,
    # RFC 3161 timestamp server (default: the provider's own for Artifact Signing, DigiCert otherwise).
    [string]$TimestampUrl = $env:VODIA_SIGN_TIMESTAMP_URL,
    # Only to check the pipeline with a self-signed certificate: does not require a trusted signature.
    [switch]$TestCertificate
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot "sign-windows.ps1")
$signing = New-SigningConfig -Thumbprint $SignThumbprint -ArtifactMetadata $SignArtifactMetadata -ArtifactDlib $SignArtifactDlib -TimestampUrl $TimestampUrl -TestCertificate:$TestCertificate
if (-not $signing) { Write-Warning "No code-signing certificate configured: building an UNSIGNED installer (see docs/code-signing.md)." }
if ($ArtifactsPath) { $env:VODIA_CTI_ARTIFACTS = $ArtifactsPath }
$out = if ($env:VODIA_CTI_ARTIFACTS) { $env:VODIA_CTI_ARTIFACTS } else { Join-Path $root "artifacts" }
[xml]$props = Get-Content -Encoding UTF8 (Join-Path $root "Directory.Build.props")
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
# Same product version in every signed file (SignPath metadata restriction): the TSP resource must match.
$rc = [IO.File]::ReadAllText((Join-Path $root "platforms\windows\tapi-tsp\src\vodiacti.rc"))
$rcVersion = [regex]::Match($rc, 'VALUE "ProductVersion", "([^"]+)"').Groups[1].Value
$rcNumeric = [regex]::Match($rc, 'PRODUCTVERSION (\d+),(\d+),(\d+)')
if ($rcVersion -ne $version -or "$($rcNumeric.Groups[1].Value).$($rcNumeric.Groups[2].Value).$($rcNumeric.Groups[3].Value)" -ne $version) {
    throw "Version mismatch: Directory.Build.props has $version, vodiacti.rc has '$rcVersion' / PRODUCTVERSION $($rcNumeric.Value)"
}
# Absolute: Edge (PDF) and WiX resolve relative paths against their own working directory.
$dist = if ($OutputPath) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath) } else { Join-Path $root "dist" }
New-Item -ItemType Directory -Force $dist | Out-Null

Push-Location $root
try {
    # 1. native TSP (x64)
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    $cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source
    if (-not $cmake -and (Test-Path $vswhere)) {
        $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($vs) { $cmake = Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe" }
    }
    if (-not $cmake -or -not (Test-Path $cmake)) { throw "CMake/MSVC not found (install VS 2022 Build Tools with C++ and Windows SDK)" }
    $native = Join-Path $out "native/x64"
    # Generator of the installed Visual Studio: GitHub's Windows runners no longer have VS 2022. An existing build
    # folder keeps the generator it was configured with; an unknown version lets CMake pick the newest itself.
    $generator = @()
    if (-not (Test-Path (Join-Path $native "CMakeCache.txt")) -and (Test-Path $vswhere)) {
        $vsVersion = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationVersion
        $generator = switch -Regex ($vsVersion) { '^17\.' { @("-G", "Visual Studio 17 2022") } '^18\.' { @("-G", "Visual Studio 18 2026") } default { @() } }
        Write-Host "Visual Studio $vsVersion -> CMake generator: $(if ($generator) { $generator[1] } else { 'CMake default' })"
    }
    & $cmake -S platforms/windows -B $native @generator -A x64
    & $cmake --build $native --config $Configuration --target vodiacti
    if ($LASTEXITCODE) { throw "native build failed" }

    # 2. payload
    $payload = Join-Path $out "payload/win-x64"
    if ([IO.Directory]::Exists($payload)) { [IO.Directory]::Delete($payload, $true) }
    New-Item -ItemType Directory -Force $payload | Out-Null
    foreach ($p in "agent/Vodia.Cti.Agent", "apps/Vodia.Cti.Cli", "apps/Vodia.Cti.Tray", "platforms/windows/installer/Vodia.Cti.TspSetup") {
        $tmp = Join-Path $out ("publish/win-x64/" + (Split-Path $p -Leaf))
        dotnet publish $p -c $Configuration -r win-x64 --self-contained -p:DebugType=none -o $tmp
        if ($LASTEXITCODE) { throw "publish $p failed" }
        Copy-Item -Path (Join-Path $tmp "*.exe") -Destination $payload
    }
    Copy-Item (Join-Path $native "$Configuration/vodiacti.tsp") $payload
    # Sign the programs before WiX embeds them (Smart App Control checks every file, not only the MSI).
    Invoke-CodeSigning $signing @(Get-ChildItem $payload -File | Where-Object Extension -in ".exe", ".tsp" | ForEach-Object FullName)

    # 3. Manual: logo and version filled in (single self-contained HTML), plus a PDF copy for dist.
    $branding = Join-Path $root "assets\branding"
    $help = Join-Path $out "help"
    New-Item -ItemType Directory -Force $help | Out-Null
    $utf8 = New-Object Text.UTF8Encoding $false
    $html = [IO.File]::ReadAllText((Join-Path $root "docs\manual\4TS-CTI-Anleitung.html"), $utf8)
    $html = $html.Replace("{{VERSION}}", $version).Replace("{{LOGO}}", [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $branding "logo-4telecom.png"))))
    $helpHtml = Join-Path $help "4TS-CTI-Anleitung.html"
    [IO.File]::WriteAllText($helpHtml, $html, $utf8)
    $edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($edge) {
        $pdf = Join-Path $dist "4TS-CTI-Anleitung-$version.pdf"
        $edgeProfile = Join-Path $out "edge-profile"
        $p = Start-Process $edge -Wait -PassThru -WindowStyle Hidden -ArgumentList "--headless", "--disable-gpu", "--no-first-run", "--user-data-dir=`"$edgeProfile`"", "--no-pdf-header-footer", "--print-to-pdf=`"$pdf`"", "`"$([Uri]::new($helpHtml).AbsoluteUri)`""
        if (Test-Path $pdf) { Write-Host "PDF: $pdf" } else { Write-Warning "PDF manual not created (Edge exit $($p.ExitCode))" }
    } else { Write-Warning "Microsoft Edge not found: PDF manual skipped" }

    # 4. MSI (WiX v4, pinned in .config/dotnet-tools.json), German dialogs with Four Telecom branding
    dotnet tool restore | Out-Null
    $wixExt = "WixToolset.Util.wixext/4.0.6"
    $wixUi = "WixToolset.UI.wixext/4.0.6"
    dotnet tool run wix extension add -g $wixExt | Out-Null
    dotnet tool run wix extension add -g $wixUi | Out-Null
    $msi = Join-Path $dist "4TS-CTI-$version-x64.msi"
    dotnet tool run wix build platforms/windows/installer/Package.wxs -arch x64 -ext $wixExt -ext $wixUi -culture de-DE `
        -d "Version=$version" -d "PayloadDir=$payload" -d "BrandingDir=$branding" -d "HelpDir=$help" -o $msi
    if ($LASTEXITCODE) { throw "wix build failed" }
    # .NET instead of Remove-Item: PowerShell 5.1 fails on 8.3 short paths (e.g. C:\Users\MLLER~1 for a user name with an umlaut).
    [IO.File]::Delete([IO.Path]::ChangeExtension($msi, ".wixpdb"))
    Invoke-CodeSigning $signing @($msi)
    Write-Host ("MSI: $msi" + $(if ($signing) { " (signed)" } else { " (UNSIGNED)" }))
} finally {
    Pop-Location
}
