# Installation (Testpakete)

Alle Pakete sind **unsignierte Testbuilds** (Version 0.1.3). Gebaut werden sie mit `scripts/package-all.ps1` und landen in `dist/`. Die Prüfsummen stehen in `dist/SHA256SUMS-*.txt`.

| Plattform | Datei | Installation | Getestet |
|---|---|---|---|
| Windows 10/11 x64 | `4TS-CTI-<Version>-x64.msi` (grafischer Installer, Taskleisten-App, Anleitung) | Doppelklick, durchklicken | 0.1.3: Installation, Upgrade, Deinstallation auf Windows 10; Anrufe ein-/ausgehend gegen eine echte Vodia 70.x. 0.2.0: Upgrade + Tray-Verbindung geprüft; Einrichtungsassistent noch nicht durchgeklickt |
| Debian/Ubuntu x64 / arm64 | `vodia-universal-cti_0.1.3_amd64.deb` / `_arm64.deb` | `sudo apt install ./….deb` | amd64: End-to-End im Container (Debian 12) gegen Mock-PBX im Vodia-70-Modus |
| Fedora/RHEL x64 / arm64 | `vodia-universal-cti-0.1.3-1.x86_64.rpm` / `.aarch64.rpm` | `sudo dnf install ./….rpm` | x86_64: Installation, Start, Deinstallation (Fedora 40) |
| andere Linux | `vodia-universal-cti-0.1.3-linux-{x64,arm64}.tar.gz` | `./install.sh` (pro Benutzer) | x64: Installation und Deinstallation |
| macOS Apple Silicon / Intel | `vodia-universal-cti-0.1.3-osx-{arm64,x64}.tar.gz` | `./install.sh` (pro Benutzer) | **nicht auf einem Mac getestet**, nur der Archivinhalt geprüft |

Ohne eigene Vodia-PBX lässt sich zum Ausprobieren die Mock-PBX nutzen (`dotnet run --project tests/mock-pbx/Vodia.Cti.MockPbx -- --port 8080`). Sie ist nicht in den Paketen enthalten.

## Windows

1. `4TS-CTI-<Version>-x64.msi` doppelklicken und den deutschen Installationsassistenten durchklicken (Willkommen → Installieren → Fertig stellen, Häkchen „4TS CTI jetzt starten und einrichten“). Weil das Paket nicht signiert ist, zeigt SmartScreen eine Warnung („Weitere Informationen“ → „Trotzdem ausführen“). Der UAC-Dialog muss bestätigt werden.
   * Der MSI installiert `vodiacti.tsp` nach `System32`, den Dienst `VodiaCtiAgent` (LocalService, wartet auf die Konfiguration), die **Taskleisten-App** `VodiaCtiTray.exe` (Autostart für alle Benutzer) und `vodia-cti` in den PATH. Den Provider registriert er per `lineAddProvider`.
2. Nach der Installation erscheint das **Telefon-Symbol in der Taskleiste** (grau = noch nicht eingerichtet; ggf. unter „^“ ausgeblendete Symbole). Ein Klick darauf (oder auf die Benachrichtigung) startet die **geführte Einrichtung** (einmal UAC bestätigen):
   1. Adresse der Telefonanlage (z. B. `pbx.firma.at`), Mandant/Domain wird vorgeschlagen
   2. Nebenstelle, Anmeldeart (Standard: Konto der Nebenstelle), Leitungsname
   3. Web-Passwort der Nebenstelle
   4. Verbindungstest – erst wenn er klappt, geht es weiter
   5. Fertigstellen: speichert alles, trägt die TAPI-Leitung ein, startet bei Bedarf den Telefoniedienst neu (abhängige Dienste wie VPN/RAS werden danach wieder gestartet)
3. Das Symbol wird **rot** (aktiv; grau = nicht angemeldet/inaktiv). Bedienung:
   * **Linksklick** → nur Schnellauswahl „Telefonieren über“ (Tischtelefon / Browser / Vodia Phone App, gilt sofort)
   * **Rechtsklick** → Gespräch beenden (während eines Gesprächs), Anrufen (Wählfenster), **Anrufe und Notizen**, Einrichtung, Optionen (Benachrichtigung, CRM-Adresse bei eingehenden Anrufen mit `{number}`/`{name}`), Protokolle, Beenden
   * Das Wählfenster öffnet sich standardmäßig nicht von selbst; Optionen → „Wählfenster automatisch anzeigen“ (dann bei F8 ohne Markierung und bei Browser-Anrufen)
   * **Anrufe und Notizen:** alle ein- und ausgehenden Gespräche (ab dem ersten Klingeln, laufende fett oben), Filter Alle/Eingehend/Verpasst/Ausgehend, Suche in Nummer/Name/Notiz, **Gesprächsnotiz** je Gespräch (wird automatisch gespeichert, auch während des Gesprächs), **Zurückrufen** per Doppelklick oder Knopf, Nummer kopieren, Eintrag löschen (Entf), **Export als CSV** (inkl. Notizen)
   * Eingehende Anrufe erscheinen als Windows-Benachrichtigung mit Nummer und Name – ein Klick öffnet das Gespräch mit Notizfeld; verpasste Anrufe ebenfalls (Klick öffnet „Verpasst“)
   * Anrufliste und Notizen liegen **verschlüsselt** (DPAPI, nur für den eigenen Windows-Benutzer lesbar) in `%APPDATA%\VodiaCti\calls.dat`, max. 2000 Einträge. Erfasst werden Gespräche, solange die Taskleisten-App läuft (sie startet automatisch bei der Anmeldung).
   * **Annehmen** erfolgt am Telefon der Nebenstelle (die Vodia-Schnittstelle bietet kein Annehmen für Tischtelefone)
4. Weitere Wege zu wählen: TAPI-Programme (Leitung „Vodia Extension &lt;Nebenstelle&gt;“), Windows-Wählhilfe `dialer.exe`, `tel:`-Links mit Rückfrage (einmalig: 4TS CTI → Optionen → Telefonlinks bzw. Assistent-Seite „Bedienung“; zentral per Gruppenrichtlinie „Standardzuordnungs-Konfigurationsdatei“, siehe Anleitung), Kommandozeile `vodia-cti dial <nummer>`
5. **Anleitung:** Startmenü → „4TS CTI Anleitung“, Rechtsklick auf das Symbol → „Hilfe / Anleitung“ oder `F1` im Einrichtungsassistenten; als PDF in `dist/4TS-CTI-Anleitung-<version>.pdf`. Quelle: [docs/manual/4TS-CTI-Anleitung.html](docs/manual/4TS-CTI-Anleitung.html). Branding (Logo Four Telecom) in `assets/branding`, neu erzeugen mit `scripts/make-branding.ps1`.
6. Protokolle: Rechtsklick auf das Symbol → „Protokolle öffnen“ bzw. Startmenü → „4TS CTI Protokolle“ (`%ProgramData%\VodiaCti\logs`)

Unbeaufsichtigte Verteilung: `msiexec /i 4TS-CTI-<Version>-x64.msi /qn EXTENSION=101` – die Tray-App startet dann erst bei der nächsten Anmeldung; die Einrichtung kann alternativ per Kommandozeile erfolgen (`vodia-cti setup` als Administrator).
7. Deinstallation: Einstellungen → Apps → „4TS CTI für Vodia“ (Hersteller Four Telecom; vor 0.4.2: „4TS CTI für Vodia“) oder MSI erneut öffnen → Entfernen. Der Provider wird abgemeldet, Dienst und Dateien werden entfernt. Konfiguration und Zugangsdaten unter `%ProgramData%\VodiaCti` bleiben erhalten. Vorher `vodia-cti credentials delete`, wenn das Passwort ebenfalls weg soll.

**Update:** Ein neueres MSI installiert man einfach darüber (MajorUpgrade). Der Provider bleibt registriert. Ist `vodiacti.tsp` noch geladen, kann Windows einen Neustart verlangen.

## Linux (deb/rpm)

```bash
sudo apt install ./vodia-universal-cti_0.1.3_amd64.deb      # oder: sudo dnf install ./vodia-universal-cti-0.1.3-1.x86_64.rpm
vodia-cti setup                                             # als normaler Benutzer, nicht als root
systemctl --user enable --now vodia-cti-agent
vodia-cti status
vodia-cti dial <nummer>
xdg-mime default vodia-cti-tel.desktop x-scheme-handler/tel # optional: tel:-Links
```

* Pakete: Programme in `/opt/vodia-cti`, `vodia-cti` in `/usr/bin`, systemd-**User**-Unit (pro Benutzer). Sie wird für alle Benutzer beim Login aktiviert.
* Das Passwort liegt im Schlüsselbund der Desktop-Sitzung (Secret Service, `secret-tool`; Abhängigkeit `libsecret-tools` bzw. `libsecret`). Auf Servern ohne Desktop-Schlüsselbund lassen sich Zugangsdaten derzeit nicht speichern.
* Konfiguration und Logs: `~/.config/vodia-cti/`
* Andere Distributionen: `tar xzf vodia-universal-cti-0.1.3-linux-x64.tar.gz && ./vodia-universal-cti/install.sh` (installiert nach `~/.local`; `uninstall.sh` entfernt die Installation wieder)

## macOS

```bash
tar xzf vodia-universal-cti-0.1.3-osx-arm64.tar.gz      # Intel-Mac: osx-x64
cd vodia-universal-cti && ./install.sh                  # pro Benutzer, kein sudo; startet den launchd-Agenten
vodia-cti setup                                         # Passwort landet im Anmelde-Schlüsselbund
vodia-cti status
```

* `install.sh` entfernt das Quarantäne-Attribut und signiert die Programme **ad hoc** (`codesign --sign -`). Ohne Signatur startet macOS auf Apple Silicon keine Programme.
* Beim ersten Zugriff auf den Schlüsselbund fragt macOS nach, ob der Zugriff erlaubt ist → „Immer erlauben“.
* Logs: `~/Library/Application Support/VodiaCti/logs/` · Deinstallation: `./uninstall.sh`
* Noch nicht vorhanden: Menüleisten-App, `tel:`-Handler und ein signiertes/notarisiertes `.pkg`. Ein `.pkg` lässt sich auf einem Mac mit `build-pkg.sh` aus dem Archiv bauen.
* **Bekanntes Risiko:** Der Keychain-Zugriff nutzt die als veraltet markierte `SecKeychain*`-API und ist auf macOS ungetestet.

## Pakete bauen

```powershell
./scripts/package-all.ps1 -ArtifactsPath C:\b\vcti    # Windows-MSI + alle Linux/macOS-Pakete
./scripts/package-windows.ps1                         # nur MSI
./scripts/package-all.ps1 -SkipWindows                # nur Linux/macOS (Docker Desktop muss laufen)
```

Voraussetzungen: .NET 8 SDK, VS 2022 Build Tools (C++ und Windows SDK), WiX v4 als lokales Tool (`dotnet tool restore`, Version in `.config/dotnet-tools.json`) und Docker Desktop (Image `debian:12` für `dpkg-deb`/`rpmbuild`).

## Für produktive Pakete (noch offen)

* **Windows:** Die Signatur ist im Build vorbereitet (ab 0.4.28): `scripts/package-windows.ps1 -SignThumbprint …` oder mit Azure Artifact Signing. Es fehlt nur noch das Zertifikat. Anleitung: [docs/code-signing.md](docs/code-signing.md). Unsignierte DLLs in svchost können AppLocker/WDAC blockieren. Eine WHQL-Signatur ist nicht nötig, denn der TSP ist eine User-Mode-DLL.
* **macOS:** „Developer ID Application“ (Programme, mit Hardened Runtime) und „Developer ID Installer“ (`.pkg`), danach `xcrun notarytool submit` und `xcrun stapler staple`.
* **Linux:** Pakete mit GPG signieren und ein apt- bzw. dnf-Repository bereitstellen.
* Der Signaturschlüssel gehört in ein HSM bzw. einen Signierdienst, nie ins Repository.
