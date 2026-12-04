# Third-party notices / Lizenzen und Abhängigkeiten

4TS CTI für Vodia is licensed under the [Apache License 2.0](LICENSE). All components it ships are open source:

## Shipped with the program (Windows installer)

| Component | License | Use |
|---|---|---|
| .NET 8 runtime (self-contained in the programs) | MIT | all .NET programs |
| Microsoft.Extensions.* (Hosting, WindowsServices, Systemd, Logging, Configuration, Options …) | MIT | service hosting, logging |
| System.Security.Cryptography.ProtectedData, System.ServiceProcess.ServiceController, System.Diagnostics.EventLog | MIT | DPAPI, service control |
| Windows SDK projection for .NET (`net8.0-windows10.0.19041.0`) | MIT | hand-over of numbers to the Vodia Phone app |
| WiX Toolset 4 – Windows Installer custom action library (`Wix4UtilCA_X64`) and dialog set (WixUI), embedded in the MSI | MS-RL | installer |
| Microsoft Visual C++ static runtime (in `vodiacti.tsp`) | Visual Studio redistributable terms | TAPI driver |

The native TAPI driver uses no other third-party library (Win32 and the Windows SDK headers only).

## Build and test only (not shipped)

| Component | License |
|---|---|
| WiX Toolset 4 (build tool) | MS-RL |
| xunit, xunit.runner.visualstudio | Apache-2.0 |
| Microsoft.NET.Test.Sdk, coverlet.collector | MIT |
| ASP.NET Core (mock PBX for tests) | MIT |
| CMake | BSD-3-Clause |

The exact versions are pinned in the `packages.lock.json` files and in `.config/dotnet-tools.json`.

The license texts of the .NET runtime and its libraries are available at <https://github.com/dotnet/runtime/blob/main/LICENSE.TXT> and <https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT>; the WiX license at <https://github.com/wixtoolset/wix/blob/main/LICENSE.TXT>.
