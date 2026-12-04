# Fehlersuche

| Symptom | Prüfung | Lösung |
|---|---|---|
| `vodia-cti status`: „CTI-Agent läuft nicht“ | `Get-Service VodiaCtiAgent` | Dienst starten; Log unter `%ProgramData%\VodiaCti\logs\agent-*.log` prüfen |
| `status` = `AUTHENTICATIONFAILED` | `vodia-cti test-connection` | Passwort mit `vodia-cti credentials set` (als Administrator) neu setzen. API-Zugriff in der PBX unter Settings → Security → Login aktivieren. Bei 2FA `adminDelegatedSession` verwenden. |
| Zugriff verweigert beim Speichern des Passworts | – | Als Administrator ausführen, denn das Credential-Verzeichnis ist auf SYSTEM, Administratoren und LocalService beschränkt |
| `status` = `CONNECTEDPOLLING` | Log: „WebSocket unavailable“ | Proxy oder Firewall lassen WebSocket nicht durch → `wss://` freigeben. Bis dahin läuft der Betrieb per Polling weiter. |
| Zertifikatsfehler | Browser-Aufruf der PBX-URL | Gültiges Zertifikat auf der PBX installieren oder die interne CA im Windows-Zertifikatsspeicher hinterlegen. **Die Prüfung lässt sich nicht abschalten.** |
| Leitung fehlt in der TAPI-Anwendung | `vodia-tspsetup list` | Provider fehlt → `vodia-tspsetup install --extension 101`. Danach den Telefoniedienst neu starten (`Restart-Service TapiSrv`; er hängt eventuell an anderen Diensten). |
| Leitung „außer Betrieb“ | `vodia-cti status` | Agent oder PBX nicht verbunden. Der TSP meldet `LINEDEVSTATE_OUTOFSERVICE`, bis die Verbindung steht. |
| TSP verbindet sich nicht mit dem Agenten | DebugView (`[vodiacti.tsp] refusing pipe…`) | Der Agent läuft nicht als LocalService (Entwicklerbetrieb) → `AllowAdminOwnedAgent=1` in `HKLM\SOFTWARE\Vodia\UniversalCti` setzen. **Nur auf Testsystemen.** |
| CLI: Zugriff auf Control-Pipe verweigert | – | Die SID des Benutzers muss in `ipc.allowedUserSids` stehen. Ein Administrator trägt den Benutzer über die Einrichtung („4TS CTI einrichten“) ein. `vodia-cti config init` in einer Administrator-Konsole trägt den aktuellen Benutzer ein. |
| Taskleiste/CLI melden „Agent nicht erreichbar“, obwohl der Dienst läuft | Agent-Protokoll | Seit 0.4.22 prüfen die Programme, dass die Pipe dem Dienst gehört. Läuft der Agent testweise in einer Admin-Konsole (`--console`), ist `AllowAdminOwnedAgent=1` unter `HKLM\SOFTWARE\Vodia\UniversalCti` nötig (nur Testsysteme). |
| Ausgehender Anruf: Tischtelefon klingelt nicht | PBX-Log | Click-to-Dial ruft zuerst das registrierte Gerät der Nebenstelle an. Prüfen, ob es registriert ist und ob die Nebenstelle Click-to-Dial nutzen darf. |
| Anruf wird nach 30 s als fehlgeschlagen gemeldet | Log | Die PBX hat den Wählauftrag angenommen, das Gespräch erschien aber nicht in `call-state`. Die Call-Objekte mit `vodia-cti monitor` prüfen (Blocker B2). |

## Diagnosebericht

```powershell
vodia-cti diag export --out C:\Temp\vodia-diag.txt
```

Der Bericht enthält Version, Betriebssystem, Konfiguration (ohne Geheimnisse, SIDs gekürzt), Validierungsergebnis, den Agent-Status und die letzten 200 Logzeilen. Rufnummern sind bis auf die letzten 3 Ziffern maskiert, Session- und Auth-Daten entfernt.
