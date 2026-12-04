# Tests

```powershell
dotnet test VodiaCti.sln            # oder ./scripts/build.ps1
```

> Bis Version 0.4.28 hieß das Produkt „Vodia TAPI / CTI“ (interne Fassung). Seit der Veröffentlichung als Open Source heißt es „4TS CTI für Vodia“; die Einträge unten verwenden den neuen Namen. Rufnummern, Anlagen- und Benutzernamen aus den echten Tests sind durch Beispielwerte ersetzt (`pbx.example.com`, Nebenstelle 205, `+43 660 12345678`).

**Open-Source-Fassung (25.11.2026):**
* In der bereinigten Kopie bestehen 230 Unit- und 36 UI-Tests.
* Der Installer-Build (MSI und PDF) läuft durch.
* Alle fünf Programme tragen den Produktnamen „4TS CTI für Vodia“ und die Version 0.4.28 (SignPath-Regel).
* Die MSI heißt `4TS-CTI-0.4.28-x64.msi` und hat denselben Upgrade-Code wie die interne Fassung.
* Nicht getestet: die GitHub-Workflows (laufen erst nach der Veröffentlichung) und die SignPath-Signatur (erst nach der Zusage).

## Ergebnis der letzten Ausführung

Umgebung: Windows 10 Pro 22H2 (10.0.19045) x64, .NET SDK 8.0.422 · Datum: 2026-11-18 · **96 von 96 bestanden** (Debug und Release).

| Kategorie | Tests | Art | Ergebnis |
|---|---|---|---|
| Rufnummern (Normalisierung, Ablehnung, SIP-URI, Vergleich) | 24 | Unit | ✅ |
| Zustandsmaschine (Happy Path, Duplikate, verspätete Events, Terminal, ungültige Übergänge, Mapping) | 9 | Unit | ✅ |
| Call-Manager (Korrelation, Click-to-Dial-Leg, Mehrfachwahl, Dedup-Fenster, Duplikate, Wiederbelebung, parallele Gespräche, am Telefon angenommen, Abbruch im Aufbau, Timeout, Aufräumen, PBX-Neustart, ungültige Nummer, Thread-Sicherheit) | 14 | Unit | ✅ |
| Reconnect-Policy | 2 | Unit | ✅ |
| Konfiguration (Validierung, https-Pflicht, Secret-Ablehnung, Roundtrip, Beispieldatei) | 13 | Unit | ✅ |
| DPAPI-Store | 1 | Unit (echtes DPAPI, CurrentUser-Scope) | ✅ |
| Vodia-Mapper (dokumentierte Felder, fehlerhafte Eingaben, Kürzung) | 8 | Unit | ✅ |
| VCTI/1-Codec | 3 | Unit | ✅ |
| Redactor | 5 | Unit | ✅ |
| Vodia-Adapter gegen Mock-PBX (Login über 3 Verfahren, Wählen → Ringback → Connected → Auflegen, Mehrfachwahl = 1 PBX-Anruf, eingehend mit Caller-ID, Reconnect und Resync, Session-Ablauf, PBX-Neustart, Polling-Fallback, falsches oder fehlendes Passwort, PBX-Fehler 500, NotSupported) | 14 | **Simulation** (HTTP + WebSocket auf Loopback) | ✅ |
| Agent über echte Named Pipe (Wählen, Events, Idempotenz, Auflegen, eingehend, HELLO-Pflicht, ungültige Eingaben, Pipe-Übernahme verhindert) | 3 | **Simulation** (Agent + Pipe echt, PBX gemockt) | ✅ |

Die Summe über die Theory-Fälle ergibt 96.

**Stand 2026-11-19: 121 von 121 bestanden.** Seit der Aufschlüsselung oben sind hinzugekommen: der Challenge-Login und die Call-Objekte von Vodia 70.x (Mock-Modus `--vodia70`), die Richtungserkennung über die DID, der Einrichtungsplaner sowie der Terminalserver-Modus. Für Letzteren gibt es Konfigurationstests und einen **Simulations**-Test: Über eine echte Named Pipe mit Mock-PBX sieht der Benutzer nur die eigene Nebenstelle, kann fremde Leitungen weder wählen noch auflegen und erhält keine fremden Ereignisse, während die TSP-Pipe alle Leitungen sieht. Ein echter RDS-Server wurde **nicht** getestet ([docs/terminal-server.md](docs/terminal-server.md)).

**0.4.6 (2026-11-19, Windows 10, echte Vodia-PBX, Nebenstelle 205):**
* Erstinstallation über den grafischen Installer: Nach „Fertig stellen“ öffnet sich der Einrichtungsassistent. Er wurde durchlaufen, danach war der Agent verbunden und die TAPI-Leitung „Vodia Extension 205“ vorhanden. ✅
* Click-to-Dial: Nummer markieren und `F8` drücken, Gerät „Tischtelefon“. Das Telefon hat geklungen, vom Benutzer bestätigt. ✅
* „Telefonieren über: Browser“ (Vodias `makecall.htm`), getestet mit Headset gegen die echte PBX: Das Gespräch kommt zustande, das hat ein Mitschnitt der Gesprächsereignisse bestätigt (RINGBACK → CONNECTED). Probleme liegen in Vodias Seite:
  * „media error“ erscheint ohne Mikrofonfreigabe.
  * Ohne „Login permanent speichern“ ist eine Anmeldung bei jedem Anruf nötig.
  * Ihr „Anruf beenden“ ist unzuverlässig.
  * Alte Tabs bleiben offen und können den nächsten Anruf sofort trennen lassen.
* 0.4.7: Das Auflegen eines Browser-Gesprächs über das Vodia-CTI-Wählfenster (REST-Hangup über die PBX) funktioniert, vom Benutzer bestätigt. ✅
* 0.4.8: `tel:`-Link (Win+R `tel:…`) öffnet die Rückfrage der Taskleisten-App. In „Standard-Apps nach Protokoll“ erscheint „4TS CTI“. Die Assistent-Seite „Bedienung“ wird angezeigt. Alles vom Benutzer bestätigt. ✅ Die Vorgabe per Gruppenrichtlinie (Standardzuordnungsdatei) ist nicht getestet.
* 0.4.10 stürzte nach `F8` ab. Ursache: `OleFlushClipboard` beim Zurückschreiben von Fremdformaten (Firefox-Inhalt). Ab 0.4.11 werden nur Text, HTML, RTF, CSV, Bild und Dateiliste als Kopie zurückgeschrieben. Danach hat `F8` im Wählmodus „App“ wieder gewählt, ohne Absturz.
* Vodia Phone App 6.2.3 als Gerät: Anrufe brechen nach ~2 s ab. Der REST-Rückruf lässt die App nicht klingeln. Getestet gegen die echte PBX, App als Nebenstelle 205 angemeldet. Die Option ist ab 0.4.13 ausgeblendet (siehe [docs/vodia-api-mapping.md](docs/vodia-api-mapping.md)).
* 2026-11-20, nach dem Update der Test-Anlage: Die Anmeldung wurde abgelehnt, weil die neue Version kein `algorithm` mehr sendet und das Passwort immer mit MD5 gehasht erwartet. Mit 0.4.15 klappt die Anmeldung wieder (Agent-Log 08:10:37, Nebenstelle 205). ✅ Wählen nach dem Update ist noch nicht erneut getestet.
* Ab 0.4.18 Fenster-Layout (`tests/ui`, 26 Tests): Optionen, Einrichtungsassistent, Anrufliste, Telefonlink-Rückfrage und Info-Fenster werden auf simulierten Arbeitsbereichen von 800×560 bis 1920×1040 geöffnet. Jedes Fenster bleibt vollständig auf dem Bildschirm, und alle Befehlsknöpfe liegen sichtbar im Fenster. Eine echte Windows-Skalierung von 125–150 % kann der Test nicht nachstellen, sie ist über `AutoScaleMode.Dpi` umgesetzt.
* 0.4.19, Browser-Modus nach dem PBX-Update: `makecall.htm` gibt es nicht mehr. 4TS CTI nutzt jetzt die Portal-Seite `dial.htm?dest=` (Versionserkennung per GET). Ein Anruf mit F8 im Browser-Modus funktioniert, vom Benutzer bestätigt. ✅
* 0.4.21, Bedienung: Linksklick auf das Symbol zeigt nur „Telefonieren über“ (Tischtelefon/Browser/App), Rechtsklick das ganze Menü inkl. „Gespräch beenden“ während eines Gesprächs. Das Wählfenster öffnet sich nur noch von selbst, wenn in den Optionen „Wählfenster automatisch anzeigen“ eingeschaltet ist (Standard aus, auch nach einem Update). Installiert und verbunden (0.4.21, PBX 70.9); UI-Tests für die Option und für die Menü-Methode von NotifyIcon. Das Klicken auf das Symbol selbst ist noch nicht durch den Benutzer bestätigt.
* 0.4.22, Sicherheitsfixes aus dem Audit vom 20.11.2026: geschützte DACL für `%ProgramData%\VodiaCti` und `logs` (MSI-SDDL und beim Speichern), exklusive temporäre Dateien für Konfiguration und Zugangsdaten, robuster Datei-Logger, Server-Identitätsprüfung der Control-Pipe in Tray/CLI/tel:, Standby-Pipes ohne Konfiguration, Besitzprüfung jeder Pipe-Instanz, begrenzte IPC-Zeilen/Befehle/Sitzungen, TSP-Nullprüfung beim Herunterfahren, strenge Parameter in vodia-tspsetup, feste Pfade und Arbeitsverzeichnis im erhöhten Assistenten, CRM-Link mit AbsoluteUri, CSV-Formelschutz, tel:-Bestätigung mit Aktivierungsverzögerung, optionale F8-Rückfrage, Steuerzeichen aus Anruferdaten entfernt. 13 neue Regressionstests (`SecurityHardeningTests`, `SecurityHardeningUiTests`); 168 Unit- und 32 UI-Tests bestehen.
* 0.4.23, Installation: Die MSI fragt „Telefonieren über“ nicht mehr ab (Willkommen → Installieren). Der Einrichtungsassistent zeigt dazu nur noch einen Hinweis und schreibt den Rechner-Standard nicht mehr nach HKLM (Methode `SaveDialDevice` entfernt). `DIALDEVICE` lässt sich für stille Installationen weiter vorgeben; unbekannte Werte werden im MSI auf `desk` gesetzt. 2 neue Tests (`InstallerDefinitionTests`); 170 Unit- und 32 UI-Tests bestehen.
* 0.4.24, Outlook/TAPI über Webtelefon/App: `DIALVIA`/`EVT DIALREQ`/`DIALACK` zwischen Agent und Taskleisten-App. SIMULATION (Agent + Named Pipes + Mock-PBX, ohne TSP und ohne echte Taskleisten-App, `TapiDialHandOffTests`): Weitergabe statt Click-to-Dial, Zuordnung zum PBX-Gespräch inkl. CONNECTED und Auflegen über TAPI, Rückfall auf das Tischtelefon (keine App, `desk`, App beendet, Antwort `DESK`), `FAILED` und Zeitüberschreitung beenden das Gespräch, TSP-Pipe darf sich nicht anmelden, fremde Sitzung darf nicht antworten, Terminalserver nur eigene Leitung mit Rückfrage. UI-Test: Rückfrage bricht nach 15 s selbst ab. 175 Unit- und 33 UI-Tests bestehen. Echter Test am 23.11.2026 durch den Anwender: Anruf aus Outlook mit „Telefonieren über: Vodia Phone App“ funktioniert (Agent-Log: `DIALVIA … app`). Browser und Terminalserver-Rückfrage wurden nicht real getestet.
* 0.4.25, Browser-Modus mit `+`-Nummern: Der Anwender meldete, dass bei `+43…` das Plus fehlt und der Anruf scheitert. Ursache im angemeldeten Portal (Chrome, Test-Anlage, 25.11.2026) geprüft, ohne Anruf: Das Wählereignis `pbx.phone.makecall` wurde abgefangen. `tel=+000999` ergibt `000999`, `tel=%2B000999` und `tel=%252B000999` ergeben `+000999`. Die PBX gibt `dest` also unkodiert an `tel` weiter. Fix: `dial.htm?dest=` mit doppelt kodierter Nummer; Unit-Tests bilden beide Weitergabe-Varianten nach. Ein echter Anruf mit `+` im Browser-Modus steht noch aus.
* 0.4.26, einheitliche Rufnummern für alle Wege und Länder: `+CC`, `00CC`, `+CC (0)`, `00CC (0)`, `(+CC)`, `+00CC`, `[0]`, geschützte Leerzeichen und Gedankenstriche werden zu `+CC…`. Nationale Nummern, Nebenstellen und Codes bleiben unverändert, `000…` und kurze `00x`-Codes ebenfalls. Der TSP gibt die Adresse jetzt mit Trennzeichen an den Agenten, damit `(0)` erkennbar bleibt. 50 neue Testfälle (AT, DE, CH, UK, US, IT, CZ, SI, AE; Auswahltext für F8) und ein Ende-zu-Ende-Test über die TSP-Pipe (Tischtelefon und Webtelefon/App). 225 Unit- und 33 UI-Tests bestehen. Der native TSP wurde nur gebaut, nicht mit einem echten TAPI-Anruf getestet.
* 0.4.27, Browser-Modus, Folgefehler: Mit der doppelten Kodierung aus 0.4.25/0.4.26 zeigte das Portal `24366012345678` (Anwender). Ursache im Portal-Code (Chrome, Test-Anlage, 25.11.2026): `dial.htm` gibt es auf dem Server nicht (404); der Service Worker des Portals beantwortet die Navigation und behält von `dest` nur Ziffern. Der Fix übergibt `+CC…` als `00CC…`. Unit-Test bildet den Service Worker nach (Ziffernfilter) und prüft die Zuordnung zum PBX-Gespräch. Die frühere Annahme (0.4.25), die PBX reiche `dest` an `tel` weiter, war falsch. Dazu: „Über 4TS CTI“ schließt mit OK/Esc wieder (Fenster ist nicht modal, `DialogResult` allein schloss es nicht; UI-Test). Ein echter Anruf mit `+` im Browser-Modus steht noch aus.
* 0.4.28, Diagnose „Anruf kommt am Handy nicht an“ (Browser-Modus), im Anrufverlauf des Portals (Chrome, Test-Anlage, 25.11.2026, nur gelesen): Die PBX wählt korrekt über Trunk „Provider“ (`final_to_dialed sip:066012345678@…`), die Trunk-Leg endet mit SIP 487 nach 0,1–1,6 s. Das Webtelefon bricht also selbst ab, bevor das Handy klingelt. Am 23.11. kam derselbe Anruf über die Vodia Phone App zustande. Nachtest des Anwenders am 25.11.2026 um 11:07–11:08: „funktioniert“. Im Portal-Verlauf stehen drei Anrufe zu `+4366012345678` mit 1,9–6,2 s Dauer, nicht angenommen; das Handy hat also geklingelt. Ob mit offenem Portal-Tab oder über das versteckte Webtelefon, hat der Anwender nicht angegeben. Ein angenommenes Gespräch im Browser-Modus ist nicht belegt. Neu: Option „Beim Windows-Start automatisch starten“ (Run-Eintrag mit `--autostart`, Standard an; Test der MSI-Definition). Programm- und Startmenü-Symbol = Taskleistensymbol (`tray-active.ico`/`tray-inactive.ico` aus `make-branding.ps1`; UI-Test). UI-Tests laufen nacheinander, und jedes Fenster hat eine eigene Logo-Kopie: Beim parallelen Lauf meldete GDI+ „Object is currently in use elsewhere“ (nur Testlauf). 230 Unit- und 36 UI-Tests bestehen.
* 0.4.29, Anruffenster für eingehende Anrufe (Anwender: Fenster kam „nicht immer“, Abheben per Klick gewünscht):
  * Ursache für fehlende Anzeige: Anrufe über Zentrale, Sammelnummer oder Warteschlange meldet die Anlage mit `inbound=false` und einem `to`, das weder Nebenstelle noch Durchwahl ist. Sie galten deshalb als ausgehend. Dazu kommt, dass Windows-Benachrichtigungen bei „Nicht stören“/Vollbild unterdrückt werden und nach 8 s verschwinden. Neu: `alerting` ohne `type=caller` = eingehend (wie das Benutzerportal, `pbx-mycalls.js`, Portal-Code 70.9 am 04.12.2026 nur gelesen) und ein eigenes Anruffenster.
  * Abheben = `remote-answer`, Ablehnen = `reject` (beide aus `modules/api.js` des Portals). Auf dem gemeinsamen TSP-Endpunkt im Terminalserver-Modus ist Abheben gesperrt.
  * Getestet: 235 Unit-/Simulations-Tests (Mock-Anlage: Abheben, Ablehnen, Rückfall auf Auflegen, abgelehnter Anruf bleibt gelistet, Nummer bleibt nach der Annahme, Terminalserver-Sperre) und 40 UI-Tests (Klick hebt ab, Fehleranzeige, Ablehnen schließt, kein Fokusdiebstahl, immer oben).
  * Echt getestet am 04.12.2026 (Anwender, Tischtelefon): Anruffenster erscheint, Klick auf das Fenster hebt ab. ✅
  * **Nicht getestet:** Abheben bei Browser/App, Ablehnen, gezielt ein Anruf über die Zentrale, was die Anlage direkt nach `reject` meldet.
* Code-Signatur im Build vorbereitet (`scripts/sign-windows.ps1`, Parameter von `package-windows.ps1`, siehe docs/code-signing.md). Getestet am 25.11.2026:
  * Fehlerfälle werden abgelehnt: Fingerabdruck mit falscher Länge, unbekanntes Zertifikat, beide Verfahren gleichzeitig, fehlende Artifact-Signing-Dateien.
  * Voller Build mit einem temporären selbst signierten Zertifikat (`-TestCertificate`): alle 5 Programme und das MSI signiert und mit DigiCert-Zeitstempel versehen, das Zertifikat geprüft.
  * Danach Zertifikat und Testausgabe gelöscht. `dist` blieb unverändert (Prüfsumme der 0.4.28-MSI wie auf der Freigabe).
  * Mit einem echten OV/EV-Zertifikat und mit Artifact Signing nicht getestet, weil keines vorhanden ist.
  * Nebenbei behoben: Ausgabepfade mit 8.3-Kurznamen (`C:\Users\MLLER~1`, Benutzername mit Umlaut) ließen `Remove-Item` unter PowerShell 5.1 scheitern.
* Die Wiederherstellung der Zwischenablage nach `F8` wurde nicht ausdrücklich geprüft.

## Was auf echter Hard- und Software geprüft wurde

| Prüfung | Ergebnis |
|---|---|
| `sc qc TapiSrv` → `NT AUTHORITY\NetworkService`, `svchost -k NetworkService` | ✅ Windows 10 |
| `vodia-tspsetup list` → `lineGetProviderList` über das echte TAPI (unimdm, kmddsp, hidphone) | ✅ Windows 10 |
| DPAPI-Verschlüsselung und -Entschlüsselung | ✅ Windows 10 |
| Named-Pipe-ACL und FirstPipeInstance (zweiter Server wird abgewiesen) | ✅ Windows 10 |
| CLI-Smoke-Test (Validierung, Ablehnung von Passwort-Argumenten, DE-Texte, Diagnoseexport) | ✅ Windows 10 |

## Lade-Test des echten TSP (2026-11-18, Windows 10 Pro 22H2 19045 x64)

Aufbau: `vodiacti.tsp` (Release, VS 2022 Build Tools 17.14, SDK 10.0.22621) in `System32`. Der Agent läuft als Dienst `VodiaCtiAgent` unter **LocalService**, registriert über `lineAddProvider` (provider id 4). Die PBX ist die **Mock-PBX** auf `127.0.0.1:18080`. Getestet wurde der echte Telefoniedienst (TapiSrv), eine echte PBX war nicht beteiligt.

| # | Test | Ergebnis |
|---|---|---|
| — | `lineAddProvider` | ❌ zuerst `LINEERR_OPERATIONUNAVAIL`. Nach dem Export von `TSPI_providerUIIdentify` und `TSPI_providerInstall`/`Remove` ✅ |
| — | TapiSrv lädt den TSP, der TSP verbindet sich mit dem Agenten (Prüfung des Pipe-Besitzers = LocalService) | ✅ (Agent-Log: „IPC client tapi-tsp connected“) |
| T1 | `tapitest --list` (x64) | ✅ „Vodia Extension 101 \| 4TS CTI für Vodia \| api 0x00020002 \| features 0x8“ |
| T2 | `lineMakeCall` → `LINE_REPLY` → DIALING → RINGBACK → CONNECTED → `lineDrop` → DISCONNECTED → IDLE → `lineDeallocateCall` → `lineClose` → `lineShutdown` | ✅ alle Schritte; Caller-ID 101 und Called-ID korrekt; Gespräch bei der PBX beendet |
| T3 | Eingehend: `LINE_APPNEWCALL`, OFFERING mit `callerId='+4319999999' callerName='Test Caller'`, am Telefon angenommen → CONNECTED, Gegenseite legt auf → DISCONNECTED | ✅ |
| T4 | Neustart des Agenten bei offener Leitung: `LINEDEVSTATE` DISCONNECTED/OUTOFSERVICE → CONNECTED/INSERVICE; danach eingehender Anruf | ✅, TapiSrv-PID unverändert |
| T6 | 10 Anrufe hintereinander | ✅ 10 von 10; TapiSrv-PID unverändert, Handles 264 → 260 |
| T6b | 11. Wählversuch innerhalb von 60 s | ✅ wird wie vorgesehen abgewiesen (`LINEERR_CALLUNAVAIL`, Rate-Limit 10/min; gilt für **alle** TAPI-Apps des Rechners zusammen) |
| T7 | 32-Bit-`tapitest --list` gegen den 64-Bit-TSP | ✅ identisches Ergebnis |
| T10 | Deinstallation (`dev-install.ps1 -Remove`): `lineRemoveProvider`, Dienst, Dateien, Registry | ✅ alles entfernt. Die DLL ließ sich ohne Neustart von TapiSrv löschen (bereits entladen). Beobachtung: `lineInitializeEx` meldet danach weiter 1 Gerät, das nicht mehr verhandelbar ist. TapiSrv behält die Geräte-ID vermutlich bis zum Neustart des Dienstes (nicht verifiziert). |

## Tests gegen eine echte Vodia-PBX (2026-11-18, Test-Anlage, Vodia 70.x, Nebenstelle 205, Windows 10 22H2)

| Test | Ergebnis |
|---|---|
| Login (Benutzerkonto der Nebenstelle) | ❌ zunächst: Legacy-MD5-Login aus der Doku wird abgelehnt (200 + `""`). ✅ nach Umstellung auf das Challenge-Verfahren der Weboberfläche (`/rest/system/login`, SHA256) |
| Session-Prüfung, Gesprächsliste (`GET /rest/user/205@…/calls`) | ✅ mit Benutzer-Session erlaubt |
| WebSocket `own-calls` | ✅ verbunden. **Liefert aber kein `call-state`**, nur `user-change`/`missed-calls` → Agent fragt bei jedem Hinweis und während laufender Gespräche sekündlich die Gesprächsliste ab (seit 0.1.2) |
| Ausgehender Anruf per TAPI `lineMakeCall` (Click-to-Dial an Mobilnummer), 0.1.1 | ❌ blieb 32 s auf DIALING: Zustände kamen nur über den 30-s-Heartbeat, `ringback` war unbekannt |
| Ausgehender Anruf per TAPI `lineMakeCall`, **0.1.2** | ✅ DIALING (+0,0 s, eigenes Telefon klingelt) → RINGBACK (+1,1 s) → CONNECTED (+4,0 s) → DISCONNECTED/IDLE nach Auflegen (+5,7 s); Called-ID und Anzeigename korrekt; `tapitest`: alle Schritte bestanden |
| Eingehender Anruf, 0.1.2 | ❌ erkannt, aber als ausgehend/RINGBACK: Anlage meldet `type=attendant`, `inbound=false`, `to` = Durchwahl `43123400205` statt `205` |
| Eingehender Anruf, **0.1.3** (Handy → 205) | ✅ `LINE_APPNEWCALL` → OFFERING (+0 s) mit Caller-ID und Name, Called-ID 205 → CONNECTED nach Abheben (+1,1 s) |
| **Auflegen vom PC** per `lineDrop` während des Gesprächs, 0.1.3 | ✅ `LINE_REPLY` 0, Gespräch bei der Anlage beendet (String-ID `…@ip:port`), DISCONNECTED → IDLE |
| Umlaute in umgeleiteter CLI-Ausgabe | ✅ behoben in 0.1.3 (UTF-8 bei Umleitung). Nur die Testkonsole von `tapitest` zeigt Umlaute noch falsch an; die TAPI-Daten sind korrekt |

## Installationspakete (2026-11-18)

| Paket | Test | Ergebnis |
|---|---|---|
| MSI x64 | `wix build` (WiX 4.0.6); administrative Entpackung (`msiexec /a`); Decompile: Dienst (LocalService), CustomActions, PATH, Startmenü, `tel:` | ✅ Inhalt korrekt |
| MSI x64 – Installation (Windows 10 22H2) | `msiexec /i … /qn EXTENSION=101`: Exit 0. Dateien, `System32\vodiacti.tsp`, Dienst Running/Auto/LocalService, PATH, Startmenü (2 Einträge), HKLM-Werte, `tel:`-Handler und Provider per `lineAddProvider` vorhanden. Konfiguration während der Agent läuft → **automatisch übernommen**, Login, TSP verbunden. `tapitest --list` und `--dial` → alle Schritte bestanden. `vodia-cti status` als Benutzer über PATH → CONNECTED | ✅ (PBX = Mock) |
| MSI x64 – Deinstallation | `msiexec /x {ProductCode} /qn`: Exit 0, kein Neustart nötig. Dateien, `vodiacti.tsp`, Dienst, PATH, Startmenü, HKLM-Schlüssel, `tel:`-Handler und RegisteredApplications entfernt; Provider per `lineRemoveProvider` abgemeldet. `%ProgramData%\VodiaCti` bleibt wie vorgesehen erhalten. TapiSrv läuft weiter | ✅ |
| Gefundener Fehler | Agent schrieb bei fehlender Konfiguration keinen Hinweis „Waiting for configuration“ (erster Durchlauf wurde übersprungen) | ✅ behoben, MSI und Unix-Pakete neu gebaut, `.deb`-Test erneut bestanden |
| `.deb` amd64 | [`tests/linux-package/test-deb.sh`](tests/linux-package/test-deb.sh) in Debian 12: Installation; Agent startet ohne Konfiguration und wartet; `config init`; Passwort im Secret Service (gnome-keyring); `test-connection`; Agent übernimmt die Konfiguration von selbst (CONNECTED); `dial` über Unix-Socket → RINGBACK; deutsche Texte per `LANG`; Deinstallation | ✅ (PBX = Mock) |
| `.rpm` x86_64 | [`test-rpm.sh`](tests/linux-package/test-rpm.sh) in Fedora 40: Installation, Abhängigkeiten, Agent-Start, Deinstallation | ✅ |
| `tar.gz` linux-x64 | [`test-tar.sh`](tests/linux-package/test-tar.sh): `install.sh` und `uninstall.sh` als Benutzer | ✅ |
| `tar.gz` osx-arm64/x64 | Archivinhalt und Dateirechte | ✅. **Auf einem Mac nicht ausgeführt** |
| `.deb`/`.rpm`/`tar.gz` arm64 | nur gebaut | ❌ nicht ausgeführt |

## Was NICHT getestet wurde

* ❌ **Echte Vodia-PBX:** Alle PBX-Tests sind Simulationen gegen die Mock-PBX, die nur die dokumentierten Formate nachbildet. Annahmen sind in [docs/vodia-api-mapping.md](docs/vodia-api-mapping.md) markiert.
* ❌ T5 (Ausfall der PBX im Systemaufbau; nur durch Integrationstests abgedeckt), T8 (Neustart von TapiSrv bzw. des Rechners), T9 (echte Anwendungen wie CRM oder `dialer.exe`)
* ❌ 32-Bit-Wählvorgang (nur `--list` mit x86)
* ❌ MSI-Installation, Upgrade, Deinstallation
* ❌ Windows 11, Linux, macOS

## Windows-TAPI-Testablauf (auf Test-VM auszuführen)

Voraussetzung: TSP gebaut, `dev-install.ps1` ausgeführt, Agent verbunden (Mock-PBX oder Test-PBX).

| # | Schritt | Befehl | Erwartung |
|---|---|---|---|
| T1 | `lineInitializeEx`, `lineNegotiateAPIVersion`, `lineGetDevCaps` | `tapitest --list` | Leitung „Vodia Extension 101 \| 4TS CTI für Vodia“, `features 0x…MAKECALL` |
| T2 | `lineOpen` → `lineMakeCall` → `LINE_REPLY` → `LINE_CALLSTATE` → `lineDrop` → IDLE → `lineClose` → `lineShutdown` | `tapitest --dial 123 --confirm-call` | `RESULT: all steps passed` |
| T3 | Eingehender Anruf mit Caller-ID | `tapitest --monitor 60` und `curl -X POST …/_mock/incoming` | `LINE_CALLSTATE OFFERING`, `callerId='+43…'` |
| T4 | Agent stoppen und starten | `Restart-Service VodiaCtiAgent` während `--monitor` | `LINE_LINEDEVSTATE` OUTOFSERVICE → INSERVICE |
| T5 | PBX-Verbindungsabbruch | Mock beenden und neu starten | Leitung außer Betrieb, danach wieder in Betrieb; Gespräche resynchronisiert |
| T6 | Mehrere aufeinanderfolgende Anrufe | T2 zehnmal | keine Lecks, kein Fehler |
| T7 | 32-Bit-Anwendung | x86-`tapitest --list` / `--dial` | gleiches Ergebnis wie x64 |
| T8 | Neustart von TapiSrv und des Rechners | `Restart-Service TapiSrv`; Reboot | Leitung weiterhin vorhanden und funktionsfähig |
| T9 | Echte Anwendungen | Windows-Wählhilfe (`dialer.exe`), CRM | Leitung auswählbar, Anruf startet |
| T10 | Deinstallation | `dev-install.ps1 -Remove` bzw. MSI | `vodia-tspsetup list` ohne vodiacti.tsp |

Die Ergebnisse dieser Tests werden hier mit Datum, Betriebssystem-Build und PBX-Version eingetragen.
