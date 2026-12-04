# Konfiguration

Datei: Windows `%ProgramData%\VodiaCti\config.json` · Linux `~/.config/vodia-cti/config.json` · macOS `~/Library/Application Support/VodiaCti/config.json`. Ein anderer Pfad wird mit `--config <pfad>` angegeben. Beispiel: [config/config.example.json](config/config.example.json). Kommentare und abschließende Kommas sind erlaubt.

**Zugangsdaten stehen nie in dieser Datei.** Eine Datei, die einen Schlüssel wie `password`, `secret`, `token` oder `session` enthält, wird beim Laden **abgelehnt**.

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `pbx.server` | – | `https://host[:port]` ohne Pfad. `http` ist nur für `localhost` (Mock) erlaubt. |
| `pbx.domain` | – | Mandant / Tenant |
| `pbx.extension` | – | Nebenstelle (`[A-Za-z0-9._-]{1,64}`) |
| `pbx.username` | `<extension>@<domain>` | Login-Name. Bei `adminDelegatedSession`/`basic` ist das das Admin-Konto. |
| `pbx.auth` | `userSession` | `userSession` \| `adminDelegatedSession` \| `basic` (siehe [technical-feasibility.md §5](docs/technical-feasibility.md)) |
| `connection.mode` | `cti` | `cti` (Modus A). `sip` (Modus B) ist noch nicht verfügbar. |
| `connection.autoReconnect` | `true` | automatische Wiederverbindung |
| `connection.events` | `auto` | `auto` (WebSocket, sonst Polling) \| `webSocket` \| `polling` |
| `connection.reconnectInitialSeconds` / `reconnectMaxSeconds` | 2 / 60 | Back-off mit Jitter. Bei falschem Passwort wird immer das Maximum gewartet. |
| `connection.requestTimeoutSeconds` | 10 | HTTP-, Verbindungs- und WebSocket-Timeout |
| `connection.heartbeatSeconds` | 30 | Session-Prüfung plus Resync, solange der WebSocket steht |
| `connection.pollIntervalSeconds` | 3 | Intervall im Polling-Betrieb |
| `tapi.lineName` | `Vodia Extension <ext>` | Anzeigename der TAPI-Leitung (wird vom Installer in HKLM übernommen) |
| `logging.level` | `Information` | `Trace` … `Critical` |
| `logging.retentionDays` | 7 | Logdateien, die älter sind, werden gelöscht. `0` = nie löschen. |
| `logging.directory` | `<config-dir>/logs` | – |
| `ipc.allowedUserSids` | `[]` | Windows-SIDs mit Zugriff auf die Control-Pipe (zusätzlich zu SYSTEM und Administratoren) |
| `lines` | `[]` | Terminalserver-Modus: Liste aus `{ extension, lineName?, userSids[] }`, je Eintrag eine TAPI-Leitung. Vorgesehen mit `pbx.auth = adminDelegatedSession`. Siehe [docs/terminal-server.md](docs/terminal-server.md). |

## Zugangsdaten

```powershell
vodia-cti credentials set        # fragt das Passwort ohne Echo ab (oder liest es aus stdin)
vodia-cti credentials delete
```

| Plattform | Speicher |
|---|---|
| Windows | DPAPI (`LocalMachine` + Entropy) in `%ProgramData%\VodiaCti\credentials\<sha256>.bin`. ACL: SYSTEM, Administratoren, LocalService. |
| Linux | Secret Service über `secret-tool` (Passwort per stdin) |
| macOS | Anmelde-Schlüsselbund über Security.framework (generisches Passwort, Dienst `vodia-cti`); **auf macOS ungetestet** |

Am einfachsten richtet man alles mit dem Assistenten ein: `vodia-cti setup` (unter Windows als Administrator, unter Linux und macOS als normaler Benutzer). Der Agent erkennt Änderungen an der Konfigurationsdatei und verbindet sich ohne Neustart neu.

## TSP-Registry (vom Installer verwaltet)

`HKLM\SOFTWARE\Vodia\UniversalCti`: `Extension`, `LineName`, im Terminalserver-Modus `Lines` (DWORD) mit `Extension<i>`/`LineName<i>`, `ConfigTool`, `ConfigToolArgs` und optional `AllowAdminOwnedAgent` (DWORD, **nur für Testsysteme**).
