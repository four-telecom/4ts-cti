# 4TS CTI für Vodia

**Computer telephony integration (CTI) for the Vodia PBX on Windows** – open source (Apache-2.0), by Four Telecom.

4TS CTI connects a Windows PC (or a terminal server) to an extension of a [Vodia PBX](https://vodia.com) (version 69 and later, tested with 70.x):

* **TAPI driver** (`vodiacti.tsp`, a TAPI 2.x Telephony Service Provider): Outlook, CRM/ERP systems and other TAPI programs dial, see the call state and hang up through the Vodia extension.
* **Taskbar app**: call status, incoming-call notifications (optionally opening a CRM search), call list with notes, CSV export.
* **Click-to-dial**: select a number anywhere and press F8; `tel:` links on web pages (with confirmation).
* **Dial device per user**: desk phone (click-to-dial: the phone rings first), browser (the PBX's web phone) or the Vodia Phone app – switched with one click on the taskbar icon. Calls from Outlook/TAPI follow this choice.
* **Terminal server**: one TAPI line per extension, Windows users mapped to their extension.
* Phone numbers in any notation are normalised (`+43 (0) 664 …`, `0043 664 …` → `+43664…`) for every country code.

```
TAPI program ─▶ TapiSrv ─▶ vodiacti.tsp ──(named pipe)──▶ 4TS CTI Agent (service) ──(HTTPS/WSS)──▶ Vodia PBX
                         taskbar app / F8 / tel: links ─┘
```

"Vodia" is a trademark of Vodia Networks Inc. This project is independent and not affiliated with or endorsed by Vodia Networks; the name is used only to say which PBX it works with. See [TRADEMARKS.md](TRADEMARKS.md).

## Download

Installers are published on the **Releases** page of this repository (`4TS-CTI-<version>-x64.msi`, Windows 10/11 x64 and Windows Server 2016+). Each release lists its changes and the SHA-256 checksums.

## Code signing policy

Windows releases are signed. Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org). Details – what is signed, who builds, reviews and approves – are in the **[code signing policy](CODE_SIGNING_POLICY.md)**.

## Install and uninstall

* **Install:** double-click the MSI and follow the wizard (administrator rights needed). Afterwards the guided setup asks for the PBX address, the extension and its web password and tests the connection before saving anything. Silent: `msiexec /i 4TS-CTI-<version>-x64.msi /qn`.
* **Uninstall:** *Settings → Apps → Installed apps → 4TS CTI für Vodia → Uninstall*, or `msiexec /x 4TS-CTI-<version>-x64.msi`. This removes the programs, the TAPI driver, the service, the autostart entry, the `tel:` registration and the Start menu entries. The machine configuration and logs in `%ProgramData%\VodiaCti` and the per-user settings in `%APPDATA%\VodiaCti` are kept for a reinstall; delete these folders to remove everything.

### What the installer changes on the system

| Change | Why | Undone by uninstall |
|---|---|---|
| Program files in `C:\Program Files\4TS CTI`, TAPI driver `vodiacti.tsp` in `System32` | the software itself | yes |
| Windows service **4TS CTI Agent** (`VodiaCtiAgent`, runs as *Local Service*) | connection to the PBX | yes |
| TAPI provider registered with the documented `lineAddProvider` API; the Telephony service may be restarted (VPN/dial-up connections are interrupted briefly – the setup asks first) | TAPI programs see the line | yes |
| Autostart entry for the taskbar app (each user can switch it off in the options) | status icon after sign-in | yes |
| `tel:` link handler offered as a choice – Windows lets only the user make it the default | phone links on web pages | yes |
| Folder `%ProgramData%\VodiaCti` with a protected access list (configuration, encrypted password, logs) | machine configuration | no (kept on purpose) |
| Install folder added to `PATH` (command line tool `vodia-cti`) | administration | yes |

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

It communicates only with the Vodia PBX entered during setup (TLS certificate always validated), opens that PBX's own web portal when calls are placed via the browser, hands numbers to the locally installed Vodia Phone app when that device is chosen, and opens the CRM address a user may configure for incoming calls. There is no telemetry and no update check. Passwords are stored encrypted with Windows DPAPI and never written to logs. Details: [SECURITY.md](SECURITY.md).

## Build from source

Requirements: Windows, .NET 8 SDK, Visual Studio 2022 or Build Tools with C++ and the Windows SDK. WiX v4 is restored as a local tool.

```powershell
dotnet tool restore
dotnet test tests/unit/Vodia.Cti.Tests
.\scripts\package-windows.ps1          # → dist\4TS-CTI-<version>-x64.msi (unsigned locally)
```

Release builds are made by GitHub Actions ([.github/workflows/release.yml](.github/workflows/release.yml)) on GitHub-hosted runners and signed through SignPath. More in [BUILD.md](BUILD.md).

## Documentation

[User manual (German)](docs/manual/4TS-CTI-Anleitung.html) · [Architecture](ARCHITECTURE.md) · [Build](BUILD.md) · [Install](INSTALL.md) · [Configuration](CONFIGURATION.md) · [Security](SECURITY.md) · [Testing](TESTING.md) · [Compatibility](COMPATIBILITY.md) · [Terminal server](docs/terminal-server.md) · [TAPI](docs/tapi-implementation.md) · [Vodia API mapping](docs/vodia-api-mapping.md) · [Troubleshooting](docs/troubleshooting.md) · [Third-party notices](THIRD-PARTY-NOTICES.md) · [Contributing](CONTRIBUTING.md)

## License

Copyright © 2026 Four Telecom. Licensed under the [Apache License, Version 2.0](LICENSE). See [NOTICE](NOTICE) and [TRADEMARKS.md](TRADEMARKS.md).

---

## Deutsch: Kurzbeschreibung

**4TS CTI für Vodia** verbindet Windows-Arbeitsplätze und Terminalserver mit einer Nebenstelle der Vodia-Telefonanlage:

* **Wählen aus Outlook, CRM und anderen TAPI-Programmen.** Gesprächszustand und Auflegen inklusive.
* **Taskleisten-App:**
  * Anrufanzeige und Anrufliste mit Notizen;
  * Wählen mit F8 aus jedem Programm;
  * `tel:`-Links auf Webseiten.
* **Telefonieren über Tischtelefon, Browser oder Vodia Phone App.** Umschalten per Linksklick auf das Symbol.
* **Rufnummern in jeder Schreibweise:** `+43`, `0043`, `+43 (0)` usw. für jede Ländervorwahl.

**Installation:** MSI doppelklicken, danach führt die Einrichtung durch Anlage, Nebenstelle und Passwort.

**Deinstallation:** Einstellungen → Apps → „4TS CTI für Vodia“.

Die Anleitung liegt unter [docs/manual/4TS-CTI-Anleitung.html](docs/manual/4TS-CTI-Anleitung.html) und nach der Installation im Startmenü („4TS CTI Anleitung“).

**Datenschutz:**
* Das Programm überträgt nur Daten an die Telefonanlage, die bei der Einrichtung eingetragen wurde.
* Dazu kommen das Webportal dieser Anlage, die Vodia Phone App und die optionale CRM-Adresse, wenn der Benutzer das so einstellt.
* Keine Telemetrie, keine Update-Abfrage.

Freie Software unter der Apache-2.0-Lizenz, © 2026 Four Telecom. Code-Signatur kostenlos über SignPath.io, Zertifikat der SignPath Foundation ([Code signing policy](CODE_SIGNING_POLICY.md)).
