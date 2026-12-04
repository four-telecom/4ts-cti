# Build

## Voraussetzungen

| Komponente | Werkzeug | In dieser Entwicklungsumgebung |
|---|---|---|
| .NET-Teile (Core, Adapter, Agent, CLI, Mock, Tests, vodia-tspsetup) | .NET SDK 8.0.4xx | ✅ vorhanden (8.0.422) |
| Native TSP, tapitest, Codec-Test | Visual Studio 2022 (Workload „Desktopentwicklung mit C++“) und Windows 10/11 SDK (`tapi.h`, `tspi.h`, `tapi32.lib`) sowie CMake ≥ 3.21 | ❌ **nicht vorhanden** |
| MSI | WiX Toolset v4 (`dotnet tool install --global wix --version 4.*`) plus `WixToolset.Util.wixext` | ❌ nicht vorhanden |

## Reproduzierbarer Build

```powershell
./scripts/build.ps1                     # restore (locked) + build + test (+ native, falls MSVC vorhanden)
./scripts/build.ps1 -Publish            # zusätzlich self-contained Single-File nach artifacts/publish/win-x64
./scripts/build.ps1 -ArtifactsPath C:\b\vcti   # bei sehr tiefen Checkout-Pfaden (MAX_PATH 260)
```

* NuGet-Versionen sind über `packages.lock.json` gesperrt (`--locked-mode`). Die Paketquelle wird über die repo-lokale `nuget.config` festgelegt.
* `Directory.Build.props`: `TreatWarningsAsErrors`, `Deterministic`, `ContinuousIntegrationBuild` in CI, gemeinsame Version.
* Linux/macOS: `./scripts/build.sh [--publish]` (ohne TSP).

## Native Komponenten

```powershell
cmake -S platforms/windows -B build/x64 -A x64
cmake --build build/x64 --config Release          # vodiacti.tsp, tapitest.exe, vcti_codec_test.exe
ctest --test-dir build/x64 -C Release
cmake -S platforms/windows -B build/x86 -A Win32   # nur tapitest (32-Bit-App-Kompatibilität)
cmake --build build/x86 --config Release --target tapitest
```

Compiler-Optionen: `/W4 /WX /permissive- /guard:cf /Qspectre /sdl`, statische CRT (`/MT`). Dadurch wird keine VC++-Redistributable in svchost geladen.

## MSI

```powershell
wix extension add WixToolset.Util.wixext
wix build platforms/windows/installer/Package.wxs -ext WixToolset.Util.wixext -arch x64 `
    -d PayloadDir=artifacts/publish/win-x64 -o artifacts/VodiaUniversalCti.msi
```

Lizenzhinweis: WiX v4 steht unter MS-RL. Für neuere WiX-Versionen die aktuellen Bedingungen prüfen, insbesondere für kommerzielle Nutzung (siehe THIRD-PARTY-NOTICES.md).

## Was tatsächlich gebaut wurde (2026-11-18, VS 2022 Build Tools 17.14, SDK 10.0.22621)

* ✅ Alle .NET-Projekte (Debug und Release), 0 Warnungen; 96 von 96 Tests bestanden
* ✅ `vodiacti.tsp` x64 (/W4 /WX, CFG, ASLR, DEP, statische CRT; Abhängigkeiten nur KERNEL32/ADVAPI32/SHELL32; 33 Exporte); `tapitest` x64 + x86; `vcti_codec_test` (CTest bestanden)
* ✅ Self-contained Publish von `vodia-cti-agent.exe`, `vodia-cti.exe`, `vodia-tspsetup.exe` (win-x64), jeweils in einen eigenen Ordner
* ⚠️ `/Qspectre` ist optional (`-DVODIA_ENABLE_SPECTRE=ON`) und braucht die VS-Komponente `Microsoft.VisualStudio.Component.VC.Runtimes.x86.x64.Spectre`. Für Release-Builds empfohlen.
* ✅ Sperrdateien: Alle Ziel-RIDs (`win-x64;linux-x64;linux-arm64;osx-x64;osx-arm64`) sind zentral in `Directory.Build.props` deklariert. `--locked-mode` funktioniert auch nach RID-spezifischem Publish.
* ✅ Installer für alle Plattformen: siehe [INSTALL.md](INSTALL.md) (`scripts/package-all.ps1`)
