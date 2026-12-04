# Sicherheit

| Anforderung | Umsetzung | Datei |
|---|---|---|
| TLS-Zertifikatsprüfung | Plattformvalidierung von `SocketsHttpHandler` und `ClientWebSocket`. Es gibt **keine** Option, sie abzuschalten. `http` ist nur für Loopback (Mock) zulässig. | `VodiaClient.cs`, `CtiConfiguration.cs` |
| Keine Weiterleitungen mit Zugangsdaten | `AllowAutoRedirect = false` | `VodiaClient.cs` |
| Zugangsdaten verschlüsselt | DPAPI (Windows), Secret Service (Linux), Keychain (macOS, geplant). Klartext wird nach Gebrauch genullt. | `CredentialStores.cs` |
| Keine Passwörter in Konfiguration, Logs oder Argumenten | Konfigurationsdateien mit Secret-Schlüsseln werden abgelehnt. `Redactor` maskiert Authorization, Session, `value`/`password`. CLI und Agent verweigern `--password…`. Das Passwort wird ohne Echo oder über stdin eingelesen. | `ConfigurationStore`, `Redactor.cs`, `Program.cs` |
| Session-Tokens | Nur im `CookieContainer` des Prozesses, nie persistiert, nie geloggt. Das Third-Party-Token ist einmalig und ~10 s gültig. | `VodiaClient.cs` |
| IPC-Zugriffsschutz | Named Pipes mit expliziter DACL (TSP-Pipe: SYSTEM, Administratoren, NetworkService; Control-Pipe: SYSTEM, Administratoren, konfigurierte SIDs), NETWORK verweigert, `FIRST_PIPE_INSTANCE`. Der TSP prüft den Pipe-Besitzer (Anti-Squatting) und verbindet mit `SECURITY_IDENTIFICATION`. Unix: Socket mit Modus 0600 in einem 0700-Verzeichnis. | `IpcListeners.cs`, `ipc_client.cpp` |
| Eingabevalidierung | Rufnummern: nur `+`, Ziffern, `*`, `#`, maximal 32 Ziffern. Internationale Schreibweisen werden einheitlich normalisiert (`00` → `+` ab 7 Ziffern, `(0)` nach der Ländervorwahl entfällt), für alle Wege an einer Stelle. Ungültige Zeichen werden **abgelehnt**, nicht entfernt. Konfiguration per Regex. PBX-Antworten: 1 MiB, 256 Zeichen pro Feld, 64 Gespräche, tolerantes Parsen. IPC: 8 KiB pro Zeile. | `PhoneNumber.cs`, `VodiaCallMapper.cs` |
| Schutz vor Mehrfachanrufen | Idempotenzschlüssel (TAPI-Request-ID), Dedup-Fenster von 5 s für dieselbe Nummer, Rate-Limit von 10 DIAL pro Minute und Client. Der Retry nach 401 ist sicher, weil die Anfrage dann nicht ausgeführt wurde. | `CallManager.cs`, `VctiServer.cs` |
| Minimale Rechte | Agent als `LocalService`. Der TSP hat keine Netzwerk- oder Dateirechte über das Nötige hinaus. Die CLI braucht zum Speichern der Zugangsdaten und der Maschinenkonfiguration Administratorrechte. | `Package.wxs` |
| Schutz des Kontos | Nach einem Authentifizierungsfehler wird immer die maximale Back-off-Zeit gewartet (keine Sperre durch Retry-Stürme). | `VodiaPbxProvider.cs` |
| Diagnoseprotokolle | Aufbewahrung konfigurierbar (`logging.retentionDays`). Der Export maskiert Rufnummern bis auf 3 Ziffern und kürzt SIDs. | `RedactingFileLogger.cs`, `diag export` |
| Testanrufe | `tapitest --dial` verlangt `--confirm-call`, die CLI fragt vor dem Wählen nach (`--yes` nur bewusst). Automatische Tests wählen ausschließlich gegen die Mock-PBX. | `tapitest.cpp`, `Program.cs` |
| Datenordner `%ProgramData%\VodiaCti` (ab 0.4.22) | Geschützte DACL ohne vererbte ProgramData-Rechte, Besitzer Administratoren (MSI per SDDL, zusätzlich bei jedem Speichern durch Setup/CLI). Temporäre Dateien werden exklusiv mit Zufallsnamen angelegt. Eine `config.json`, die nicht Administratoren/SYSTEM gehört, wird vom Setup ignoriert. Der Ordner `credentials` erhält Besitzer Administratoren; fremde Dateien darin werden gelöscht. | `SecureFiles.cs`, `CtiConfiguration.cs`, `CredentialStores.cs`, `Package.wxs` |
| IPC-Server-Identität (ab 0.4.22) | Taskleisten-App, `tel:` und CLI akzeptieren die Control-Pipe nur, wenn sie LocalService/SYSTEM gehört (Administratoren nur mit `AllowAdminOwnedAgent`). Der Agent hält beide Pipe-Namen auch ohne gültige Konfiguration (Standby) und nutzt nur Pipe-Instanzen, die ihm selbst gehören. | `VctiClient.cs`, `IpcListeners.cs`, `AgentRuntime.cs` |
| IPC-Grenzen (ab 0.4.22) | Zeilenlimit wird beim Lesen erzwungen, max. 8 gleichzeitige Befehle je Sitzung, Antworten mit 10-s-Frist, HELLO innerhalb von 10 s, max. 16 Sitzungen je Windows-Benutzer. | `BoundedLineReader.cs`, `VctiServer.cs` |
| TAPI-Anrufe über Webtelefon/App (ab 0.4.24) | Nur die Taskleisten-App auf der Control-Pipe kann sich als Wählgerät einer Leitung melden (Terminalserver: nur für die eigene Leitung). Der Agent normalisiert die Nummer vorher, Antworten (`DIALACK`) nimmt er nur von der adressierten Sitzung an, offene Aufträge sind auf 32 begrenzt und verfallen nach 30 s. Rate-Limit wie bei DIAL. Gesperrte oder inaktive Windows-Sitzung → Tischtelefon. Terminalserver → Rückfrage mit Aktivierungsverzögerung. | `DialHandlers.cs`, `VctiServer.cs`, `TrayContext.cs` |
| Native Härtung | `/guard:cf /Qspectre /sdl /DYNAMICBASE /NXCOMPAT`, statische CRT, Exceptions gelangen nie nach TapiSrv | `CMakeLists.txt`, `tsp.cpp` |

## Bekannte Einschränkungen

* **MD5-Login:** Der von Vodia dokumentierte `auth`-Login überträgt `md5(passwort)`. Das ist nur innerhalb von TLS akzeptabel. Der Hash ist passwortäquivalent und wird deshalb wie ein Passwort behandelt (redigiert, nie gespeichert).
* **DPAPI LocalMachine:** Jeder Prozess, der die Datei lesen kann, kann sie auch entschlüsseln. Der Schutz beruht auf der Datei-ACL. Die Alternative wäre CurrentUser-DPAPI des Dienstkontos, was die Einrichtung durch Administratoren verkompliziert.
* `AllowAdminOwnedAgent` lockert die Prüfung des Pipe-Besitzers und ist nur für Testsysteme gedacht.
* **Terminalserver-Modus:** Die Trennung nach Windows-Benutzern gilt nur für die Control-Pipe (Taskleisten-App, CLI, `tel:`). TAPI-Anwendungen sehen über TapiSrv alle Leitungen, weil TSPI keine Benutzeridentität liefert. Das Admin-Konto der PBX kann alle konfigurierten Nebenstellen steuern und ist entsprechend zu schützen. Siehe [docs/terminal-server.md](docs/terminal-server.md).
* Sicherheitsprüfung mit dem Cloudflare-Skill `security-audit` am 20.11.2026 (nur Quelltext). Die Befunde sind behoben; die Regressionstests stehen in `SecurityHardeningTests` und `SecurityHardeningUiTests`. Der Bericht selbst ist intern und nicht Teil dieses Repositorys. Ein externes Review steht noch aus.
* **TAPI über Browser/App:** Beim Tischtelefon braucht jeder TAPI-Anruf das Abheben. Mit Webtelefon oder App startet er sofort. Ein Programm, das unter demselben Windows-Benutzer läuft, kann deshalb ohne Rückfrage einen Anruf auslösen (das konnte es über das Webportal auch bisher). Abschaltbar in den Optionen.
* **F8** wählt die markierte Nummer sofort (Produktentscheidung). Eine Webseite kann beeinflussen, was die Taste kopiert. Wer das ausschließen will, schaltet in den Optionen „Vor dem Wählen mit der Taste nachfragen“ ein.
* Der Agent läuft unter dem gemeinsamen Konto `LocalService` (ohne eigene Dienst-SID); andere LocalService-Dienste haben dieselben Rechte wie der Agent. Das ist keine Windows-Sicherheitsgrenze, eine eigene Dienst-SID ist als Härtung geplant.

## Meldung von Schwachstellen / Reporting a vulnerability

Bitte vertraulich melden, nicht in öffentlichen Issues: über **GitHub → Security → „Report a vulnerability“** (private Sicherheitsmeldung) dieses Repositorys. Wir bestätigen den Eingang und melden uns mit einer Einschätzung.

Please report privately, not in public issues: use **GitHub → Security → "Report a vulnerability"** (private vulnerability reporting) of this repository.
