<#
.SYNOPSIS
  Reproducible build of 4TS CTI für Vodia on Windows.
.DESCRIPTION
  1. .NET: restore (locked), build, test.
  2. Native (if CMake + MSVC are available): TSP x64 + x86 test tools, codec test via CTest.
  3. Optional -Publish: self-contained single-file binaries + vodiacti.tsp into artifacts\publish\win-x64.
  Use -ArtifactsPath with a short directory when the checkout path is deep (MAX_PATH).
#>
param(
    [string]$Configuration = "Release",
    [string]$ArtifactsPath = "",
    [switch]$Publish,
    [switch]$SkipNative
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ($ArtifactsPath) { $env:VODIA_CTI_ARTIFACTS = $ArtifactsPath }
$out = if ($env:VODIA_CTI_ARTIFACTS) { $env:VODIA_CTI_ARTIFACTS } else { Join-Path $root "artifacts" }

Push-Location $root
try {
    dotnet restore VodiaCti.sln --locked-mode
    if ($LASTEXITCODE) { throw "restore failed" }
    dotnet build VodiaCti.sln -c $Configuration --no-restore
    if ($LASTEXITCODE) { throw "build failed" }
    dotnet test VodiaCti.sln -c $Configuration --no-build --logger "trx;LogFileName=results.trx"
    if ($LASTEXITCODE) { throw "tests failed" }

    $native = Join-Path $out "native"
    # CMake from PATH, otherwise the copy bundled with VS 2022 / Build Tools (located via vswhere).
    $cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not $cmake -and (Test-Path $vswhere)) {
        $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($vs) {
            $candidate = Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
            if (Test-Path $candidate) { $cmake = $candidate }
        }
    }
    if (-not $SkipNative) {
        if ($cmake) {
            $ctest = Join-Path (Split-Path $cmake) "ctest.exe"
            & $cmake -S platforms/windows -B "$native/x64" -G "Visual Studio 17 2022" -A x64
            & $cmake --build "$native/x64" --config $Configuration
            if ($LASTEXITCODE) { throw "native x64 build failed" }
            & $ctest --test-dir "$native/x64" -C $Configuration --output-on-failure
            if ($LASTEXITCODE) { throw "native tests failed" }
            # 32-bit tapitest: verifies that 32-bit TAPI applications reach the 64-bit TSP through TapiSrv.
            & $cmake -S platforms/windows -B "$native/x86" -G "Visual Studio 17 2022" -A Win32
            & $cmake --build "$native/x86" --config $Configuration --target tapitest
            if ($LASTEXITCODE) { throw "native x86 tapitest build failed" }
        } else {
            Write-Warning "CMake/MSVC not found - native TSP was NOT built (see BUILD.md)."
        }
    }

    if ($Publish) {
        $pub = Join-Path $out "publish/win-x64"
        if ([IO.Directory]::Exists($pub)) { [IO.Directory]::Delete($pub, $true) }  # .NET API: PS 5.1 Remove-Item fails on 8.3 paths
        New-Item -ItemType Directory -Force $pub | Out-Null
        # Each app is published into its own folder, so outputs of referenced projects can never
        # overwrite another app's single-file executable; only the .exe goes into the payload.
        foreach ($p in "agent/Vodia.Cti.Agent", "apps/Vodia.Cti.Cli", "platforms/windows/installer/Vodia.Cti.TspSetup") {
            $tmp = Join-Path $out ("publish/tmp/" + (Split-Path $p -Leaf))
            dotnet publish $p -c $Configuration -r win-x64 --self-contained -p:PublishSingleFile=true -p:DebugType=none -o $tmp
            if ($LASTEXITCODE) { throw "publish $p failed" }
            Copy-Item -Path (Join-Path $tmp "*.exe") -Destination $pub
        }
        [IO.Directory]::Delete((Join-Path $out "publish/tmp"), $true)
        $tsp = Join-Path $native "x64/$Configuration/vodiacti.tsp"
        if (Test-Path $tsp) { Copy-Item $tsp $pub } else { Write-Warning "vodiacti.tsp not available - MSI cannot be built." }
        Write-Host "Published to $pub"
    }
} finally {
    Pop-Location
}
