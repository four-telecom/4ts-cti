# Kompatibilität

| Ziel | Status | Anmerkung |
|---|---|---|
| Windows 10 x64 (22H2) | **getestet**: TSP geladen, Wählen, Auflegen, eingehend, Agent-Neustart | PBX dabei = Mock |
| Windows 11 x64 | ungetestet | gleiche TAPI-Architektur erwartet |
| Windows ARM64 | nicht vorgesehen | TSP müsste für ARM64 gebaut werden |
| 32-Bit-Windows | nicht unterstützt | Das MSI verlangt `VersionNT64` |
| 64-Bit-TAPI-Anwendungen (TAPI 2.0–2.2, auch TAPI 3 über die 2.x-Brücke) | erwartet | TSPI wird mit 0x00020000–0x00020002 ausgehandelt |
| 32-Bit-TAPI-Anwendungen | **getestet** (`lineGetDevCaps` mit x86-`tapitest`); 32-Bit-Wählvorgang noch offen | `SysWOW64\tapi32.dll` ist vorhanden (geprüft) und kommuniziert per RPC mit dem 64-Bit-TapiSrv. Ein 32-Bit-TSP ist nicht nötig. |
| TAPI-Anwendungen mit TAPI 1.4 | wahrscheinlich | TAPI übersetzt zwischen API- und TSPI-Version; ungetestet |
| Vodia PBX 70.x vor 70.9 | **getestet gegen echte PBX** (Test-Anlage, bis 2026-11-19; genaue Version nicht erfasst) | siehe Versionsmatrix unten |
| Vodia PBX 70.9 | **getestet gegen echte PBX** (Test-Anlage, Update vom 2026-11-20, Version vom Treiber erkannt) | Anmeldung, Wählen, Browser-Modus über `dial.htm` |
| Vodia PBX 69.x | Simulation (Mock), nicht real getestet | Challenge „2x“, `call-state`-Ereignisse |
| Vodia PBX < 69 | Simulation (Mock), nicht real getestet | alte MD5-Anmeldung (`PUT /rest/system/session`), `call-state`-Ereignisse |
| Linux (x64, systemd) | Engine baubar, Agent ungetestet | Phase 5 |
| macOS | PLANNED | Phase 5 |

## Vodia-PBX-Versionen

4TS CTI erkennt die Unterschiede zwischen den Anlagenversionen zur Laufzeit selbst. Konfiguriert werden muss dafür nichts.

| Bereich | ältere Versionen (< 69) | 69.x | 70.x vor 70.9 | 70.9 (Test-Anlage ab 2026-11-20) | Wie 4TS CTI das erkennt |
|---|---|---|---|---|---|
| Anmeldung (Konto der Nebenstelle) | `PUT /rest/system/session` mit MD5 | Challenge, `algorithm` „2x“ (MD5) | Challenge, `algorithm` „1x“ (Klartext im Hash) | Challenge **ohne** `algorithm`, immer MD5 | Gibt es `/rest/system/login` nicht (404), wird die alte Anmeldung genutzt. Sonst entscheidet `algorithm`: fehlt es, wird MD5 verwendet. |
| Zu viele Fehlversuche | – | – | – | HTTP 429 + `Retry-After` | Eigene Meldung „too many login attempts“ |
| Gesprächsereignisse | `call-state`-Push | `call-state`-Push | nur `user-change`, dann REST-Abgleich | wie 70.x | Beide Arten werden verarbeitet. Bei `user-change` folgt sofort ein Abgleich, während Gesprächen jede Sekunde. |
| Wählen im Browser | `makecall.htm` | `makecall.htm` | `makecall.htm` | `dial.htm?dest=` (Webportal) | Anonymer GET auf `/dial.htm` (200 = neu), 10 Minuten zwischengespeichert |
| „Gespräche führen“ der Vodia-Apps (`user_settings`) | nicht vorhanden | nicht vorhanden¹ | vorhanden | vorhanden | 404 = nicht unterstützt. Der Abgleich entfällt dann ohne Fehlermeldung. |
| Versionsanzeige | – | – | `version` in der Sitzung¹ | `version` in der Sitzung | Feld `version` aus `GET /rest/system/session` nach der Anmeldung. Wird ins Agent-Protokoll geschrieben, steht in `vodia-cti status` und im Fenster „Über 4TS CTI“. |

¹ Nicht an einer echten Anlage dieser Version geprüft, sondern aus dem Verhalten abgeleitet.

Jede Generation läuft im Test `Works_with_every_known_pbx_generation` gegen die Mock-PBX vollständig durch: Anmeldung, Wählen, Rufaufbau, Auflegen, eingehender Anruf mit Rufnummer, Versionserkennung und App-Einstellung. **Real getestet** sind nur 70.x vor 70.9 und 70.9 (Test-Anlage). Für andere Versionen meldet bitte die im Fenster „Über 4TS CTI“ angezeigte Version und das Agent-Protokoll, wenn etwas nicht funktioniert.

## Funktionsmatrix je Betriebsart

| Funktion | Modus A (CTI, MVP) | Modus A + CSTA (Phase 3) | Modus B (SIP, Phase 4) |
|---|---|---|---|
| Wählen | ✅ | ✅ | ✅ |
| Eingehend + Caller-ID | ✅ | ✅ | ✅ |
| Auflegen | ✅ | ✅ | ✅ |
| Annehmen | ❌ | geplant | geplant |
| Halten/Fortsetzen | ❌ | geplant | geplant |
| Blind/Attended Transfer | ❌ | geplant | geplant |
| DND / Weiterleitung | ❌ | geplant | – |
| Audio am PC | – | – | geplant |
