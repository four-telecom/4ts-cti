# TAPI-Implementierung (vodiacti.tsp)

Quellen: [`platforms/windows/tapi-tsp/src`](../platforms/windows/tapi-tsp/src) · Status: **gebaut und von TapiSrv auf Windows 10 geladen und getestet** (gegen die Mock-PBX). Siehe [TESTING.md](../TESTING.md).

## Prozess- und Rechtemodell

```
TAPI-Anwendung (x64 oder x86) ──RPC──▶ TapiSrv (svchost, NetworkService)
                                          └─ lädt vodiacti.tsp (x64, statische CRT)
                                               └─ Named Pipe \\.\pipe\VodiaCti.Tsp.v1  (VCTI/1)
                                                     ▼
                                         VodiaCtiAgent (Dienst, LocalService)
                                               └─ HTTPS/WSS ──▶ Vodia PBX
```

* Im TSP läuft **kein** Netzwerk-, TLS- oder JSON-Code. Er braucht nur Pipe-I/O mit Overlapped-Handles, einen Reader-Thread und ein rekursives Mutex.
* Pipe-DACL (Agent): SYSTEM, Administratoren und NetworkService (TapiSrv) erhalten Lese- und Schreibrecht, NETWORK wird abgewiesen. Die erste Instanz entsteht mit `FILE_FLAG_FIRST_PIPE_INSTANCE`.
* Schutz gegen Pipe-Squatting (TSP): Der Besitzer des Pipe-Objekts muss `LocalService` oder `LocalSystem` sein. Für Entwicklungsumgebungen gibt es zusätzlich `HKLM\SOFTWARE\Vodia\UniversalCti\AllowAdminOwnedAgent=1`.
* Der Client öffnet mit `SECURITY_IDENTIFICATION`. Der Agent kann TapiSrv also nicht impersonieren.
* **Mehrere Leitungen (ab 0.4.0):** `TSPI_providerEnumDevices` meldet `HKLM\…\Lines` Leitungen (fehlt der Wert oder ist er 0, ist es 1 Leitung; höchstens 500). Jede Leitung hat eigene Werte für Nebenstelle, Namen und PBX-Verbindungsstatus. Leitung i entspricht der Agent-Leitung i, Call-IDs sind als `<leitung>.<id>` qualifiziert. Eine Filterung nach Benutzer gibt es im TSP nicht ([terminal-server.md](terminal-server.md)).

## Exportierte Funktionen

| Funktion | Art | Verhalten |
|---|---|---|
| `TSPI_lineNegotiateTSPIVersion` | sync | Bereich 0x00020000–0x00020002, auch für `INITIALIZE_NEGOTIATION` |
| `TSPI_providerEnumDevices` | sync | 1 Leitung, 0 Phones (MVP) |
| `TSPI_providerInit` / `TSPI_providerShutdown` | sync | Liest die HKLM-Werte `Extension`, `LineName`, `ConfigTool` und startet bzw. stoppt den IPC-Client. Der TSP ist voll reentrant. |
| `TSPI_lineGetDevCaps` | sync | Unicode; ProviderInfo „4TS CTI für Vodia“; `LINEFEATURE_MAKECALL`; `dwMaxNumActiveCalls=1`; Geräteklasse `tapi/line`; PermanentLineGuid ab 2.2. **Kein** `LINEDEVCAPFLAGS_CLOSEDROP`. |
| `TSPI_lineGetAddressCaps` | sync | Adresse = Nebenstelle; `LINEADDRCAPFLAGS_DIALED`; `dwCallFeatures` aus den Agent-Fähigkeiten |
| `TSPI_lineGetAddressID`, `…GetNumAddressIDs`, `…GetAddressStatus`, `…GetLineDevStatus`, `…SetStatusMessages`, `…GetID` (`tapi/line`) | sync | – |
| `TSPI_lineOpen` / `TSPI_lineClose` | sync | Beim Öffnen kommt ein `SYNC`, damit bereits laufende Gespräche gemeldet werden. Beim Schließen bleiben die Gespräche bestehen, sie laufen am Telefon weiter. |
| `TSPI_lineSetDefaultMediaDetection`, `…ConditionalMediaDetection` | sync | nur `INTERACTIVEVOICE` |
| `TSPI_lineMakeCall` | **async** | Prüft die Zieladresse (Ziffern, `+*#`, Trennzeichen, T/P-Präfix). `W @ $ , ; !` → `LINEERR_INVALADDRESS`. Danach `DIAL` mit Idempotenzschlüssel `tapi-<requestId>`. Ab 0.4.26 gibt der TSP die Adresse **mit** Trennzeichen weiter; der Agent normalisiert sie (`PhoneNumber.TryNormalize`: `+43 (0) 664 …`, `0043 …` → `+43664…`), denn `(0)` ist nur mit den Klammern erkennbar. |
| `TSPI_lineDrop` | **async** | `HANGUP`. Kommt der Drop noch während MakeCall, wird er vorgemerkt. Ist das Gespräch schon beendet, gibt es sofort OK und IDLE. |
| `TSPI_lineCloseCall` | sync | Gibt das Call-Objekt frei. Ein offener Drop wird abgeschlossen. |
| `TSPI_lineAnswer`, `…Hold`, `…Unhold`, `…BlindTransfer` | async | Nur wenn der Agent die Fähigkeit meldet. Sonst sofort `LINEERR_OPERATIONUNAVAIL`. |
| `TSPI_lineGetCallInfo`, `…GetCallStatus`, `…GetCallAddressID`, `…SetAppSpecific` | sync | Caller-ID und Called-ID inklusive Namen; `dwCallFeatures` passend zum Zustand |
| `TSPI_providerUIIdentify` | sync | Liefert den Pfad der eigenen DLL. **Pflicht**, sobald TUISPI-Funktionen exportiert werden. Ohne diese Funktion schlug `lineAddProvider` auf Windows 10 mit `LINEERR_OPERATIONUNAVAIL` fehl (getestet). |
| `TSPI_providerInstall` / `…Remove` | sync | Obsolet, aber laut Remarks zu `lineAddProvider` wird `TSPI_providerInstall` zur Prüfung aufgerufen. Hier No-op. |
| `TUISPI_providerInstall` / `…Remove` / `…Config` | UI-Kontext | Install und Remove sind No-ops (das MSI erledigt alles). Config startet das Konfigurationswerkzeug. |

Nicht exportierte Funktionen (`lineDial`, `lineSetupTransfer`, `lineForward`, `lineGetIcon`, `lineGetDevConfig`, Phone-API, …) beantwortet TAPI mit `LINEERR_OPERATIONUNAVAIL`. **Dieses TAPI-Verhalten ist auf einem Testsystem zu bestätigen.**

## Ereignisse und Zustände

| Agent (`EVT CALL … state`) | `LINE_CALLSTATE` | Modus |
|---|---|---|
| `DIALING` | `LINECALLSTATE_DIALING` | – |
| `RINGBACK` | `LINECALLSTATE_RINGBACK` | – |
| `OFFERING` | `LINECALLSTATE_OFFERING` | dwParam3 = `LINEMEDIAMODE_INTERACTIVEVOICE` |
| `CONNECTED` | `LINECALLSTATE_CONNECTED` | `LINECONNECTEDMODE_ACTIVE` |
| `ONHOLD` | `LINECALLSTATE_ONHOLD` | – |
| `TRANSFERRING` | `LINECALLSTATE_ONHOLDPENDTRANSFER` | – |
| `DISCONNECTED` | `LINECALLSTATE_DISCONNECTED` | NORMAL, BUSY, NOANSWER, REJECT, UNREACHABLE, UNAVAIL, UNKNOWN |
| (lineDrop erfolgreich) | `LINECALLSTATE_IDLE` | – |

* Gespräche, die nicht über TAPI entstanden sind (eingehend, oder am Telefon gewählt), werden mit `LINE_NEWCALL` gemeldet. Liefert TAPI `htCall == NULL` (Backlog), wird das Gespräch verworfen.
* **Reihenfolge bei MakeCall:** Zuerst kommt `ASYNC_COMPLETION`, danach `LINE_CALLSTATE`. `OUT`-Ereignisse, die vor der DIAL-Antwort eintreffen, werden geparkt und anschließend dem Gespräch zugeordnet.
* Agent getrennt: `LINEDEVSTATE_DISCONNECTED` und `OUTOFSERVICE`, die Gespräche bleiben. Nach dem Reconnect folgen `HELLO` und `SYNC`. Gespräche, die im Snapshot fehlen, werden mit `DISCONNECTED/UNKNOWN` beendet.
* Jede asynchrone Anfrage wird **genau einmal** abgeschlossen, auch bei Timeout (15 s), IPC-Abbruch, `lineClose` oder `lineCloseCall`.

## Fehlerabbildung

| Agent-Status | TAPI-Fehler |
|---|---|
| `NOTSUPPORTED` | `LINEERR_OPERATIONUNAVAIL` |
| `INVALIDARG` | `LINEERR_INVALADDRESS` (Wählen) / `LINEERR_INVALPARAM` |
| `NOTCONNECTED`, IPC unterbrochen | `LINEERR_RESOURCEUNAVAIL` |
| `NOTFOUND` | `LINEERR_INVALCALLHANDLE` |
| `REJECTED` (PBX 4xx, Rate Limit) | `LINEERR_CALLUNAVAIL` |
| `AUTHFAILED`, `TIMEOUT`, `FAILED` | `LINEERR_OPERATIONFAILED` |

## IPC-Protokoll VCTI/1

UTF-8, eine Nachricht pro Zeile (LF), Felder durch TAB getrennt. `%`, TAB, CR und LF werden als `%25 %09 %0D %0A` kodiert. Die maximale Zeilenlänge beträgt 8 KiB.

```
→ REQ <id> HELLO 1 <client>          ← RES <id> OK 1 <caps> <agentVersion>
→ REQ <id> SYNC                      ← EVT LINE … , EVT CALL … (alle aktiven), dann RES <id> OK
→ REQ <id> LINES                     ← RES <id> OK <n> {<lineId> <ext> <name> <status>}
→ REQ <id> STATUS                    ← RES <id> OK <status> <caps> <activeCalls> <lastError>
→ REQ <id> DIAL <lineId> <nummer> [<idempotenzschlüssel>]   ← RES <id> OK <callId>
→ REQ <id> HANGUP|ANSWER|HOLD|RESUME <callId>               ← RES <id> OK | <FEHLER> <text>
→ REQ <id> TRANSFER <callId> <ziel>
← EVT LINE <lineId> <CONNECTED|CONNECTEDPOLLING|RECONNECTING|AUTHENTICATIONFAILED|…> <caps>
← EVT CALL <lineId> <callId> <IN|OUT|UNKNOWN> <state> <reason> <remoteNumber> <remoteName> <seq>

Nur Control-Pipe (Taskleisten-App), ab 0.4.24:
→ REQ <id> DIALVIA <lineId> <desk|browser|app>               ← RES <id> OK
← EVT DIALREQ <lineId> <token> <nummer> <callId> <confirm 0|1>
→ REQ <id> DIALACK <token> <OK|FAILED|DESK> [<text>]         ← RES <id> OK | NOTFOUND
```

**TAPI-Anrufe über Webtelefon/App:** Hat die Taskleisten-App einer Leitung `browser` oder `app` gemeldet, wird ein `DIAL` über die TSP-Pipe nicht per Click-to-Dial gewählt. Der Agent legt das Gespräch an (DIALING, Antwort an den TSP sofort), schickt `EVT DIALREQ` an genau diese Sitzung und ordnet den Anruf, den Webtelefon oder App dann absetzen, über die Rufnummer zu (wie bei Click-to-Dial). `FAILED` oder keine Antwort innerhalb von 30 s beendet das Gespräch; `DESK` wählt doch per Click-to-Dial. Ohne angemeldete App, bei gesperrter oder inaktiver Windows-Sitzung und bei `desk` gilt das bisherige Verhalten. `DIALVIA` und `DIALACK` werden auf der TSP-Pipe abgelehnt, Wählaufträge von Taskleisten-App und CLI werden nie umgeleitet, und nur die adressierte Sitzung kann einen Auftrag beantworten. Im Terminalserver-Modus meldet sich eine App nur für die eigene Leitung an und fragt vor dem Wählen nach (`confirm=1`).

Fähigkeits-Bits: Dial=1, Hangup=2, Answer=4, Hold=8, Resume=16, BlindTransfer=32, AttendedTransfer=64, CallEvents=128, DND=256.

Schutz im Agenten: `HELLO` ist Pflicht, es gilt ein Rate-Limit von 10 DIAL pro Minute und Verbindung, höchstens 16 Clients und 15 s Timeout pro Befehl.

## Installation (dokumentiertes Verfahren)

1. Das MSI kopiert `vodiacti.tsp` nach `%SystemRoot%\System32`, denn `lineAddProvider` kopiert keine Dateien.
2. Das MSI installiert den Dienst `VodiaCtiAgent` (LocalService).
3. `vodia-tspsetup install --extension 101` setzt die HKLM-Werte des Produkts und ruft **`lineAddProvider("vodiacti.tsp")`** auf.
4. Die Deinstallation ruft **`lineRemoveProvider(id)`** auf. Die ID wird über `lineGetProviderList` ermittelt.

Die Telefonie-Registry (`…\Telephony\Providers`) wird **nicht** direkt verändert.

## 32-/64-Bit

* Auf 64-Bit-Windows läuft TapiSrv als 64-Bit-Prozess, deshalb wird nur ein **x64-TSP** installiert.
* 32-Bit-TAPI-Anwendungen sprechen über `tapi32.dll` (SysWOW64) per RPC mit TapiSrv. Ein 32-Bit-TSP ist daher **nicht** nötig. Das muss mit dem x86-Build von `tapitest` bestätigt werden (PLANNED, siehe [COMPATIBILITY.md](../COMPATIBILITY.md)).
