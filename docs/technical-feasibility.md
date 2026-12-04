# Technische Machbarkeitsanalyse

Stand: 2026-11-18 · Grundlage: offizielle Vodia-Dokumentation (Banner „PBX Current version: 70.6“) und Microsoft-TSPI-Referenz auf learn.microsoft.com.

## Kennzeichnung

| Kennzeichen | Bedeutung |
|---|---|
| **VERIFIED** | In der offiziellen Dokumentation nachgewiesen (Quelle angegeben). |
| **TESTED** | Zusätzlich durch einen ausgeführten Test belegt. Die Art des Tests ist angegeben: *Mock* = gegen die Mock-PBX, *Win10* = auf echtem Windows 10 22H2 (19045). |
| **PLANNED** | Vorgesehen, aber noch nicht implementiert oder noch nicht gegen eine echte Anlage verifiziert. |
| **UNSUPPORTED** | Über die dokumentierten Schnittstellen nicht möglich. Die Funktion liefert einen definierten Fehler. |

> **Wichtig:** Kein Test wurde bisher gegen eine **echte Vodia-PBX** ausgeführt. *TESTED (Mock)* belegt nur, dass unsere Implementierung die dokumentierten Formate korrekt verarbeitet. Es belegt nicht, dass die echte Anlage sich exakt so verhält.

## 1. Nachweislich vorhandene Vodia-Schnittstellen

| Schnittstelle | Zweck | Status | Quelle |
|---|---|---|---|
| `PUT /rest/system/session` mit `{"name":"auth","value":"<login> <md5(passwort)>"}`, danach Cookie `session=<id>` | Benutzer-Login | VERIFIED (PHP-Beispiel), TESTED (Mock) | [vodia-php-rest-api](https://doc.vodia.com/docs/vodia-php-rest-api) |
| `POST /rest/system/session` + Basic-Auth (Admin) `{"name":"3rd","username":"40","domain":"…"}` → Einmal-Token (~10 s), dann `POST {"name":"session","value":token}` → `Set-Cookie: session=…` | Delegierte Benutzer-Session („Third-Party-Login“) | VERIFIED, TESTED (Mock) | [thirdparty](https://doc.vodia.com/docs/thirdparty) |
| `GET /rest/system/session` | Gültigkeit der Session prüfen | VERIFIED, TESTED (Mock) | [websocket-reference](https://doc.vodia.com/docs/websocket-reference) |
| HTTP Basic Auth (Admin-Konto mit API-Berechtigung) | Alternative Authentifizierung | VERIFIED | [click2dial](https://doc.vodia.com/docs/click2dial) |
| `POST /rest/user/{ext}@{domain}/calls` `{"remote-dial": n}` | Click-to-Dial | VERIFIED, TESTED (Mock) | [click2dial](https://doc.vodia.com/docs/click2dial) |
| `GET /rest/user/{ext}@{domain}/calls` | Liste der Gespräche (Elemente mit `id`) | VERIFIED, TESTED (Mock) | [click2dial](https://doc.vodia.com/docs/click2dial) |
| `POST /rest/user/{ext}@{domain}/calls` `{"hangup": id}` | Gespräch beenden | VERIFIED, TESTED (Mock) | [click2dial](https://doc.vodia.com/docs/click2dial) |
| `wss://{pbx}/websocket?domain=…&user=…` | Echtzeit-Ereignisse | VERIFIED, TESTED (Mock) | [websocket](https://doc.vodia.com/docs/websocket) |
| WS `{"action":"own-calls","subscribe":true}` → Push `{"action":"call-state","calls":[…]}` (vollständige Liste, `[]` = keine Gespräche) | Gesprächszustände der eigenen Nebenstelle | VERIFIED, TESTED (Mock) | [websocket-reference](https://doc.vodia.com/docs/websocket-reference) |
| Call-Objekt-Felder `id, type, from, from-name, from-number, to, to-name, to-number, state ∈ {alerting, connected, early, confirmed}` | Zuordnung und Status | VERIFIED, TESTED (Mock) | [websocket-reference](https://doc.vodia.com/docs/websocket-reference) |
| WS `avoid-disconnect`, Reconnect nach ca. 10 s, danach Session-Prüfung | Verbindungsmanagement | VERIFIED | [websocket-reference](https://doc.vodia.com/docs/websocket-reference) |
| CSTA (TR-087 / ECMA-323 / ECMA-354): MakeCall, AnswerCall, ClearConnection, HoldCall, RetrieveCall, SingleStepTransferCall, TransferCall, ConsultationCall, MonitorStart, Get/SetDoNotDisturb, Get/SetForwarding | Vollständige First-Party-Steuerung | VERIFIED (nur Funktionsnamen). Transport, Port, Authentifizierung und Nachrichtenformat sind **nicht dokumentiert** | [csta-api](https://doc.vodia.com/docs/csta-api) (als „Unlisted page“ markiert) |
| WS `sdp-packet`, `sdp-200ok`, `sip-bye`, `wrtc-hold`, `sip-register` | WebRTC-Softphone im Browser (der Client **ist** das Endgerät) | VERIFIED | [websocket-reference](https://doc.vodia.com/docs/websocket-reference) |
| OpenAPI-Spezifikation | – | **NICHT AUFFINDBAR**: [api-reference](https://doc.vodia.com/api-reference/) wird clientseitig gerendert und war nicht maschinell lesbar | – |

## 2. Unterstützte Telefoniefunktionen (Modus A, MVP)

| Funktion | Mechanismus | Status |
|---|---|---|
| Ausgehendes Gespräch starten | REST `remote-dial` | VERIFIED, TESTED (Mock) |
| Eingehende Gespräche mit Rufnummer und Name signalisieren | WS `call-state` (`from-number`, `from-name`) | VERIFIED, TESTED (Mock) |
| Gesprächszustände (Klingeln, Verbunden, Beendet) | WS `call-state` und REST-Liste | VERIFIED, TESTED (Mock) |
| Am Tischtelefon angenommenes Gespräch erkennen | Zustand `connected` im Snapshot | VERIFIED, TESTED (Mock) |
| Auflegen | REST `hangup` | VERIFIED, TESTED (Mock) |
| Mehrere gleichzeitige Gespräche (Anzeige) | Snapshot enthält alle Gespräche | VERIFIED, TESTED (Mock) |
| Verbindungsverlust erkennen und wiederherstellen, Resynchronisierung | WS-Close, Heartbeat (`GET /rest/system/session`), REST-Liste | VERIFIED, TESTED (Mock) |
| Abgelaufene Session erneuern | Neuer Login | VERIFIED, TESTED (Mock) |
| Polling-Fallback ohne WebSocket | REST-Liste | TESTED (Mock) |
| Halten-Status anzeigen | Status mit `hold` (nicht in der dokumentierten Liste) | PLANNED (defensive Abbildung, unverifiziert) |

## 3. Nicht unterstützte Funktionen (über die dokumentierte REST/WS-API für Tischtelefone)

| Funktion | Status | Verhalten / Alternative |
|---|---|---|
| Annehmen am Tischtelefon (`lineAnswer`) | seit 0.4.29 über `remote-answer` (wie das Vodia-Benutzerportal; nicht auf doc.vodia.com) | Fähigkeit Answer wird gemeldet, nur für klingelnde eingehende Anrufe. Ob das Telefon abhebt, hängt vom Gerät ab; mit echtem Telefon noch ungetestet. |
| Halten/Fortsetzen (`lineHold`/`lineUnhold`) | UNSUPPORTED → PLANNED über CSTA `HoldCall`/`RetrieveCall` | `wrtc-hold` gilt nur für WebRTC-Gespräche. |
| Blind Transfer | UNSUPPORTED → PLANNED über CSTA `SingleStepTransferCall` | WS `blind-transfer2` erscheint nur als Codebeispiel ohne Schema, deshalb nicht verwendet. |
| Attended Transfer, Konferenz | UNSUPPORTED → PLANNED (CSTA `ConsultationCall`/`TransferCall`) | – |
| DND setzen, Rufumleitung | UNSUPPORTED → PLANNED (CSTA `SetDoNotDisturb`/`SetForwarding`) | DND ist nur lesbar (`blf`-Push). |
| Ablehnen | UNSUPPORTED (`hangup` auf ein klingelndes Gespräch ist möglich, ob es ein „Reject“ ist, ist nicht verifiziert) | – |
| Webhooks / Action-URLs | Nicht gefunden | – |

## 4. Erforderliche Berechtigungen

* Laut [websocket](https://doc.vodia.com/docs/websocket) muss der API-Zugriff im Admin-Modus unter **Settings → Security → Login** aktiviert sein.
* **userSession:** Konto der Nebenstelle (`101@example.com`). Ob ein reines Benutzerkonto `/rest/user/{u}/calls` aufrufen darf, ist **nicht ausdrücklich dokumentiert**. Das muss mit einer echten Anlage getestet werden (Blocker B1).
* **adminDelegatedSession:** Admin- oder Mandanten-Admin-Konto mit API-Berechtigung. Daraus wird eine Session ausschließlich für die Nebenstelle erzeugt (dokumentiert).
* **basic:** Admin-Konto mit API-Berechtigung. Bei aktivem zweiten Faktor ist Basic-Auth gesperrt, solange die API nicht explizit freigegeben ist ([second-factor](https://doc.vodia.com/docs/second-factor), ab 69.5.4).

## 5. Authentifizierungsmechanismus (Entscheidung)

1. **Standard: `userSession`.** Damit liegen keine Admin-Zugangsdaten auf dem Arbeitsplatz. Login gemäß PHP-Beispiel, das MD5 des Passworts wird übertragen (TLS ist Pflicht). Die Session-ID wird aus `Set-Cookie` oder alternativ aus dem JSON-Body übernommen.
2. **`adminDelegatedSession`** für zentral verwaltete Installationen (dokumentierter Third-Party-Login).
3. **`basic`** nur, wenn 1 und 2 nicht verfügbar sind.

Erneuerung: Bei 401/403 auf REST oder einem negativen Heartbeat meldet sich der Agent neu an und baut den WebSocket neu auf. Wiederholte Fehlanmeldungen warten das Maximum der Back-off-Zeit, damit das Konto nicht gesperrt wird.

## 6. Architekturentscheidung

* **Modus A zuerst**, und zwar ausschließlich über dokumentierte REST- und WebSocket-Schnittstellen. Für diesen Modus ist **keine SIP-Registrierung nötig**.
* **Native TSP-DLL (C++17, TSPI 2.0–2.2)** im Telefoniedienst. Sie hat keinen Netzwerkcode und spricht über eine lokale Named Pipe (`VCTI/1`) mit dem **Agenten**.
* **Agent (.NET 8, Windows-Dienst unter `LocalService`)**: Vodia-Adapter, Zustandsmaschine, Reconnect, Zugangsdaten (DPAPI), Logging. Dieselbe Engine läuft unter Linux und macOS.
* **Fähigkeiten sind datengetrieben**: Der Agent meldet seine verifizierten Fähigkeiten, und der TSP veröffentlicht in `LINEDEVCAPS`/`LINEADDRESSCAPS` nur diese. Ein späterer CSTA-Adapter schaltet Halten und Vermitteln frei, ohne dass der TSP geändert werden muss.
* **Modus B (SIP-Endpoint)** ist eine eigenständige Erweiterung (siehe [sip-integration.md](sip-integration.md)).

## 7. Risiken, Blocker und Abhängigkeiten

| # | Risiko / Blocker | Auswirkung | Maßnahme |
|---|---|---|---|
| B1 | Rechte eines Benutzerkontos auf `/rest/user/{u}/calls` und den WebSocket sind nicht ausdrücklich dokumentiert | Eventuell ist `adminDelegatedSession` nötig | Test mit echter Anlage; beide Verfahren sind implementiert |
| B2 | Form der Call-Objekte bei Click-to-Dial (zuerst klingelt das eigene Telefon) ist nicht dokumentiert | Falsche Richtung oder Nummer | Korrelation über die gewählte Nummer (implementiert und getestet). Verifikation an der echten Anlage nötig. |
| B3 | Antwortformat der REST-Liste und der Dial-/Hangup-Antworten ist nicht dokumentiert | Parser-Annahmen | Tolerante Parser; Annahmen sind in [vodia-api-mapping.md](vodia-api-mapping.md) markiert |
| B4 | CSTA: Transport und Authentifizierung undokumentiert | Halten, Vermitteln, Annehmen nicht verfügbar | Vodia-Support oder [csta_api_example](https://doc.vodia.com/docs/csta_api_example) prüfen |
| B5 | In dieser Umgebung fehlen MSVC, Windows SDK, CMake und WiX | TSP und MSI hier nicht gebaut | Build-Host mit VS 2022 ([BUILD.md](../BUILD.md)) |
| B6 | Laut Doku kann `lineAddProvider` bei aktivem TAPI einen Neustart auslösen | Installer-UX | MSI behandelt den Neustart über Restart Manager; Verhalten auf Win10/11 testen |
| R1 | Vodia-Versionen unter 70 (z. B. `welcome.htm?session=` erst ab 70) | Kompatibilitätsadapter nötig | PLANNED |
| R2 | MD5-Login: schwache Hash-Funktion, nur über TLS akzeptabel | Sicherheit | TLS erzwungen; `adminDelegatedSession` als Alternative |

## 8. Microsoft TSPI: verifizierte Fakten

| Fakt | Status | Quelle |
|---|---|---|
| Pflicht: Basic-Telephony-Funktionen (`TSPI_lineMakeCall`, `lineDrop`, `lineGetDevCaps`, …) | VERIFIED | [TSPI basic telephony functions](https://learn.microsoft.com/en-us/windows/win32/tapi/tspi-basic-telephony-functions) |
| `TSPI_providerEnumDevices` ist ab TAPI 2.0 Pflicht | VERIFIED | [TSPI_providerEnumDevices](https://learn.microsoft.com/en-us/windows/desktop/api/tspi/nf-tspi-tspi_providerenumdevices) |
| Asynchrone Funktionen liefern `dwRequestID` und melden genau eine `ASYNC_COMPLETION` | VERIFIED | [ASYNC_COMPLETION](https://learn.microsoft.com/en-us/windows/desktop/api/tspi/nc-tspi-async_completion) |
| `LINE_NEWCALL`: dwParam1 = HDRVCALL, dwParam2 = LPHTAPICALL; bei NULL ist TAPI überlastet | VERIFIED | [LINE_NEWCALL](https://learn.microsoft.com/en-us/windows/win32/tapi/line-newcall) |
| Keine UI im TSP-Kontext; UI läuft über TUISPI im Anwendungsprozess | VERIFIED | [TSP UI DLL interface](https://learn.microsoft.com/en-us/windows/win32/tapi/the-telephony-service-provider-ui-dll-interface) |
| `lineAddProvider` kopiert keine Dateien und ruft die Provider-Installation auf | VERIFIED | [lineAddProvider](https://learn.microsoft.com/en-us/windows/desktop/api/tapi/nf-tapi-lineaddprovider) |
| `TSPI_providerInstall` ist obsolet, stattdessen `TUISPI_providerInstall` | VERIFIED | [TSPI_providerInstall](https://learn.microsoft.com/en-us/windows/desktop/api/tspi/nf-tspi-tspi_providerinstall) |
| TapiSrv läuft als `NT AUTHORITY\NetworkService` in `svchost -k NetworkService` | TESTED (Win10, `sc qc TapiSrv`) | lokale Prüfung |
| Inbox-TSPs liegen als `*.tsp` in `System32` | TESTED (Win10) | lokale Prüfung |
| `lineGetProviderList` über P/Invoke (`vodia-tspsetup list`) | TESTED (Win10) | lokale Prüfung |
| TSPI-Versionswerte 0x00020000/…02 | Aus `tapi.h`-Konvention; auf den gelesenen Seiten nicht ausdrücklich bestätigt | – |
| 32-Bit-Anwendungen erreichen einen 64-Bit-TSP über TapiSrv (RPC) | TESTED (Win10, x86-`tapitest --list`) | lokale Prüfung |
| `lineAddProvider` erfordert bei TUISPI-Exporten `TSPI_providerUIIdentify` (sonst `LINEERR_OPERATIONUNAVAIL`) | TESTED (Win10) | lokale Prüfung |
| TSP wird von TapiSrv geladen; MakeCall, Drop, LINE_NEWCALL/CALLSTATE, LINEDEVSTATE | TESTED (Win10, PBX = Mock) | [TESTING.md](../TESTING.md) |

## Kompatibilitätsmatrix Vodia ↔ TSPI ↔ TAPI-Anwendung

| TAPI-Anwendung | TSPI-Funktion | Vodia-Mechanismus | Status |
|---|---|---|---|
| `lineGetDevCaps` / `lineGetAddressCaps` | `TSPI_lineGetDevCaps`/`…AddressCaps` | lokal (Fähigkeiten vom Agenten) | implementiert, nicht gebaut |
| `lineOpen` / `lineClose` | `TSPI_lineOpen`/`Close` | – (Agent hält Verbindung) | implementiert, nicht gebaut |
| `lineMakeCall` | `TSPI_lineMakeCall` (async) | REST `remote-dial` | implementiert; Agent-Seite TESTED (Mock) |
| `LINE_CALLSTATE` / `LINE_APPNEWCALL` | `LINE_NEWCALL`, `LINE_CALLSTATE` | WS `call-state` | implementiert; Agent-Seite TESTED (Mock) |
| `lineGetCallInfo` (Caller-ID) | `TSPI_lineGetCallInfo` | `from-number`/`from-name` | implementiert; Agent-Seite TESTED (Mock) |
| `lineDrop` | `TSPI_lineDrop` (async) | REST `hangup` | implementiert; Agent-Seite TESTED (Mock) |
| `LINE_LINEDEVSTATE` (In/Out of service) | `LINE_LINEDEVSTATE` | Verbindungsstatus des Agenten | implementiert, nicht gebaut |
| `lineAnswer` | exportiert; prüft Fähigkeit | `remote-answer` (seit 0.4.29) | nur bei klingelndem eingehendem Anruf |
| `lineHold` / `lineUnhold` / `lineBlindTransfer` | exportiert; prüft Fähigkeit | CSTA (PLANNED) | liefert `LINEERR_OPERATIONUNAVAIL` |
| `lineDial`, `lineSetupTransfer`, `lineForward`, `lineGetIcon`, Phone-Geräte | nicht exportiert | – | TAPI liefert `LINEERR_OPERATIONUNAVAIL` |

## Verwendete offizielle Dokumentation

Vodia: <https://doc.vodia.com/>, <https://doc.vodia.com/api-reference/>, <https://doc.vodia.com/docs/websocket>, <https://doc.vodia.com/docs/websocket-reference>, <https://doc.vodia.com/docs/click2dial>, <https://doc.vodia.com/docs/thirdparty>, <https://doc.vodia.com/docs/second-factor>, <https://doc.vodia.com/docs/csta-api>, <https://doc.vodia.com/docs/vodia-php-rest-api>, <https://doc.vodia.com/docs/rest-api-acd-info>, <https://doc.vodia.com/docs/vodiahub>, <https://web.vodia.com/desktop-app>

Microsoft: <https://learn.microsoft.com/en-us/windows/win32/tapi/telephony-service-providers-start-page>, <https://learn.microsoft.com/en-us/windows/win32/tapi/tspi-basic-telephony-functions>, <https://learn.microsoft.com/en-us/windows/win32/tapi/life-cycle-of-a-telephony-service-provider>, <https://learn.microsoft.com/en-us/windows/win32/tapi/tspi-versioning>, <https://learn.microsoft.com/en-us/windows/win32/tapi/line-newcall>, <https://learn.microsoft.com/en-us/windows/desktop/api/tspi/> (TSPI-Referenz), <https://learn.microsoft.com/en-us/windows/desktop/api/tapi/nf-tapi-lineaddprovider>, <https://learn.microsoft.com/en-us/windows/desktop/api/tapi/ns-tapi-linedevcaps>
