# Vodia-API-Mapping

Alle von diesem Projekt verwendeten Vodia-Schnittstellen sind zentral in [`VodiaApi.cs`](../providers/Vodia.Cti.Providers.Vodia/VodiaApi.cs) definiert. **Neue Endpunkte dürfen erst verwendet werden, wenn sie hier mit Quelle eingetragen sind.**

## Verifiziert an einer echten Anlage (Test-Anlage, Vodia 70.x, 2026-11-18)

| Beobachtung | Quelle |
|---|---|
| Die Weboberfläche meldet sich per Challenge-Response an: `POST /rest/system/login` `{"method":"get-password","username":u}` → `{"id":"<16>","challenge":"<32>","timeout":n,"algorithm":"1x"\|"2x","totp":false}`; dann `{"method":"login-password","id":id,"username":u,"hash":sha256hex(u + ":" + p + ":" + challenge)}` mit `p = algorithm=="2x" ? md5hex(passwort) : passwort` | `js/welcome.js` der Anlage + `vodia-cti diag login` |
| Kein Cookie bei `GET /rest/system/session` (anonym) und `get-password` | `diag login` |
| Abgelehnter `login-password`: **403** mit leerem Body | `diag login` |
| Abgelehnter Legacy-Login `PUT /rest/system/session` `auth`: **200** mit Body `""` (leerer JSON-String) | `diag login` |
| Session-ID wird von der Weboberfläche als JSON-String gelesen und per `document.cookie = "session=…"` gesetzt (Google/Microsoft-Login) | `js/welcome.js` |
| **Challenge-Login mit Benutzerkonto der Nebenstelle (`205`, Algorithmus `1x`) erfolgreich**, Session per Cookie, `GET /rest/system/session` gültig | `vodia-cti test-connection` (Agent 0.1.1) |
| `GET /rest/user/205@pbx.example.com/calls` mit Benutzer-Session erlaubt, liefert JSON-Array → **Blocker B1 für das Lesen gelöst** | `test-connection` |
| WebSocket `wss://pbx.example.com/websocket?domain=…&user=205` mit Session-Cookie: Verbindung + `own-calls` aufgebaut (Status CONNECTED, kein Polling-Fallback) | Agent-Log / `vodia-cti status` |
| Nach Upgrade: TAPI-Leitung „Vodia Extension 205“ sichtbar (`tapitest --list`) | Windows 10, MSI 0.1.1 |
| WebSocket `own-calls` sendet bei Anrufen **kein** `call-state`, nur `{"action":"user-change","extensions":[…]}` und `missed-calls` | `vodia-cti diag events` |
| Click-to-Dial `remote-dial` mit Benutzer-Session funktioniert. Gesprächsobjekt der REST-Liste: `id` (String, z. B. `h8vklbu@pbx`), `type` (`caller` solange das eigene Gerät klingelt, danach `extcall`), `from` = `to` = Gegenstelle als `Name <sip:nummer@domain>`, `inbound` (false → true sobald das Ziel gerufen wird), `state` `alerting` → **`ringback`** → `connected`, `start`, `now`, `connect` (ab Annahme), `cmc`, `comment`, `registrations`; **keine** `from-number`/`to-number`/`*-name` | `diag events`, Anruf an Mobilnummer |
| Abbildung (seit 0.1.2): `caller`+`alerting` → DIALING, `ringback` → RINGBACK, `connected` → CONNECTED, Richtung aus `inbound`, Name aus Display-Name | TAPI-Test: alle Schritte bestanden |
| Eingehender Anruf (über Durchwahl): `type=attendant`, **`inbound=false`**, `from` = `"Name" <sip:anrufer@domain>`, `to` = `"…" <sip:DURCHWAHL@domain>` (z. B. `43123400205` für 205), `state` `alerting` → `connected`, `id` = SIP-Call-ID `…@ip:port` | `diag events`, Anruf Handy → 205 |
| ⇒ `inbound` ist **nicht** verlässlich (true bei ausgehendem Click-to-Dial, false bei eingehendem Anruf). Richtung seit 0.1.3: eigene Nebenstelle exakt → from==to (Click-to-Dial) → eigene Durchwahl in `to`/`from` → erst zuletzt `inbound` | Mapper + Tests |
| `POST …/calls {"hangup":"<String-ID>"}` mit Benutzer-Session beendet das Gespräch | TAPI `lineDrop` vom PC |
| Anruf über Zentrale / Sammelnummer / Warteschlange: `to` ist weder die Nebenstelle noch ihre Durchwahl, `inbound=false` → bis 0.4.28 als **ausgehend** erkannt (kein Anruffenster). Seit 0.4.29: `state=alerting` ohne `type=caller` = klingelt bei der Nebenstelle = eingehend (nicht, wenn `from` die eigene Durchwahl ist). So entscheidet auch das Benutzerportal (`pbx-mycalls.js`: Hinweis und Annehmen-Knöpfe nur bei `alerting`, ausgehend zeigt `ringback`). | Portal-Code 70.9 gelesen (2026-12-04); Mapper-Tests. **Echter Anruf über die Zentrale noch nicht getestet.** || `POST …/calls {"remote-answer":id}` / `{"reject":id}`: nicht auf doc.vodia.com, aber vom Benutzerportal selbst verwendet (`modules/api.js` `remoteAnswer`/`callReject`; `pbx-mycalls.js`: Knopf „accept-remote“ bei `alerting` auf einem anderen Gerät der Nebenstelle, „reject-call“ zum Ablehnen). Seit 0.4.29: Anruffenster „Abheben“ (und TAPI `lineAnswer`) bzw. „Ablehnen“ (und `lineDrop` eines klingelnden Anrufs). Ob das Gerät wirklich abhebt, hängt vom Telefon ab. | Portal-Code 70.9 gelesen; Mock-Tests. **Mit echtem Telefon noch nicht getestet.** |

## Verwendete Endpunkte

| Lokale Operation | HTTP / WS | Body / Nachricht | Quelle | Annahmen (ASSUMPTION) |
|---|---|---|---|---|
| Login `userSession` | `PUT /rest/system/session` | `{"name":"auth","value":"<user> <md5hex(pw)>"}` | vodia-php-rest-api | Session in `Set-Cookie: session=`, **oder** als JSON-String im Body. Beides wird akzeptiert. Login-Name ist `ext@domain` (konfigurierbar). |
| Login `adminDelegatedSession` | `POST /rest/system/session` + `Authorization: Basic` | `{"name":"3rd","username":"<ext>","domain":"<d>"}` → `"<token>"` | thirdparty | – |
| Token aktivieren | `POST /rest/system/session` | `{"name":"session","value":"<token>"}` → `Set-Cookie: session=` | thirdparty | – |
| Login `basic` | `Authorization: Basic` bei jeder Anfrage | – | click2dial | WebSocket mit Basic-Header ist nicht dokumentiert. Schlägt er fehl, wird automatisch auf Polling umgestellt. |
| Session prüfen | `GET /rest/system/session` | – | websocket-reference | 401/403 = ungültig |
| Gesprächsliste | `GET /rest/user/<ext>@<d>/calls` | → JSON-Array | click2dial | Elemente haben dieselbe Form wie `call-state.calls[i]` |
| Wählen | `POST /rest/user/<ext>@<d>/calls` | `{"remote-dial":"<nummer>"}` | click2dial | Antwortinhalt wird ignoriert; 2xx = angenommen. Das optionale `name` wird nicht gesendet. |
| Auflegen | `POST /rest/user/<ext>@<d>/calls` | `{"hangup":<id>}` | click2dial | `id` numerisch, wenn die PBX sie numerisch geliefert hat, sonst als String |
| Wählen im Browser (WebRTC, ab 0.4.4) | Standardbrowser öffnet `https://<pbx>/makecall.htm?destnumber=<nummer>` | – | [webrtc-clicktocall](https://doc.vodia.com/docs/webrtc-clicktocall) | Nur bei „Telefonieren über: Browser“. Anmeldung durch den Benutzer im Browser („Anmeldung merken“). Die dokumentierte Variante mit `user`/`pass` in der URL wird **nicht** genutzt (keine Zugangsdaten in URLs). Für das Wählen per REST ist keine Gerätewahl dokumentiert ([click2dial](https://doc.vodia.com/docs/click2dial)). Seit 0.4.10 läuft die Seite in einem versteckten Fenster des Standardbrowsers (Chromium `--app` bzw. Firefox `-new-window`). Am 2026-11-19 mit Headset gegen die echte PBX getestet: Das Gespräch kommt zustande, Auflegen per REST funktioniert. |
| „Gespräche führen“ der Vodia-Apps (ab 0.4.16) | `GET`/`POST /rest/domain/<d>/account/<ext>/user_settings` | `GET` → `{"settings":{"appremotedial":{"value":""\|"false"\|"true"}}}`; `POST {"table":"users","settings":[{"name":"appremotedial","value":"false"}]}` | nicht auf doc.vodia.com dokumentiert; belegt durch den Code der Anlage (`modules/api.js` `getAllSettings`/`setSettings`, `pbx-form-preferences.js`: `""` = Standard, `"false"` = In dieser App, `"true"` = Tischtelefon) | Kontoweit, gilt für alle Vodia-Apps der Nebenstelle. 4TS CTI setzt nur bei „Telefonieren über: Vodia Phone App“ den Wert `false`. Eine laufende App übernimmt ihn erst nach einem Neustart, denn das Portal meldet sich nur nach eigenem Speichern neu an oder ab (`sip-register` / `remove-registration`). Agent-Befehl `APPPREF`. Mock-Test vorhanden. |
| Wählen im Browser bei neuerer PBX-Version (ab 0.4.19) | Standardbrowser öffnet `https://<pbx>/dial.htm?dest=<nummer>` | – | nicht auf doc.vodia.com dokumentiert. Belegt durch den Code der Anlage (Test-Anlage, seit 2026-11-20): `makecall.htm` gibt es nicht mehr. `pbx-form-preferences.js` meldet das Portal per `navigator.registerProtocolHandler("tel", "/dial.htm?dest=%s")` als tel:-Handler an. Das angemeldete Portal wählt über `js/protocol-handler.js` (`?tel=` → `pbx.phone.makecall`). | 4TS CTI prüft per anonymem GET auf `/dial.htm`, ob die Seite existiert (200 = neue Version, sonst `makecall.htm`), und merkt sich das 10 Minuten. Die Anmeldung erfolgt im Browser (Portal-Login), keine Zugangsdaten in der URL. Am 2026-11-20 gegen Test-Anlage mit F8 getestet: Der Anruf läuft im Portal (Firefox), vom Benutzer bestätigt. Ab 0.4.27: `dial.htm` ist keine Seite der Anlage (404). Die Navigation beantwortet der **Service Worker** des Portals (`service-worker.js`, am 2026-11-25 auf Test-Anlage gelesen). Er behält von `dest` nur die **Ziffern** (`replace(/\D/g,'')`) und gibt sie per BroadcastChannel `vodia_dialer` an den offenen Portal-Tab. Ein `+` kommt deshalb nie durch: 0.4.24 machte aus `+43…` `43…`, die doppelte Kodierung in 0.4.25/0.4.26 machte `243…` daraus. 4TS CTI übergibt internationale Nummern deshalb mit der Auslandsvorwahl `00` (`+43…` → `0043…`). `*` und `#` entfernt der Service Worker ebenfalls. |
| Vodia Phone App (Store 6.2.3) | `tel:<nummer>` an das Paket `Vodia.62512B2464B56_kfe6kkc5k4f2y` (Windows-Launcher) | – | App-Manifest: `tel`, `callto`, `sip`, `sips`, `vodia`, `im` | Getestet 2026-11-19, App als Nebenstelle 205 angemeldet. Der Anruf beginnt (RINGBACK) und endet nach ~2 s mit NORMAL, reproduzierbar. Der REST-Rückruf lässt nur das Tischtelefon klingeln, nicht die App. Das Webportal, das die App nutzt, nimmt keinen Wählbefehl von der Anlage an. Seine Websocket-Aktionen laut `modules/websocket.js`: `acd-call`, `activity`, `blf`, `callerid`, `call-state`, `chat(s)`, `conf-add-id`, `conf-remove-id`, `crmcall`, `crmcontact`, `emergency-call`, `fax-update`, `missed-calls`, `mute`, `new-vm`, `outbound`, `rec-start`, `rec-stop`, `sip-register`, `stats-change`, `user-change`, `videoconf`, `wallboard`. Mit F8 übergeben hält der Anruf (Benutzer, 0.4.11). Ab 0.4.14 gehen Wählfenster und Rückruf deshalb denselben Weg: Erst schließt sich das eigene Fenster, dann wird die Nummer übergeben. `DialPreference.VodiaAppSupported = true`. Der Calls-Endpunkt kennt laut `modules/api.js` auch `remote-answer`, `remote-hold` und `remote-resume`. Diese sind nicht auf doc.vodia.com dokumentiert und werden nicht genutzt. |
| Ereignisse | `wss://<pbx>/websocket?domain=<d>&user=<ext>` (Cookie `session`) | nach dem Öffnen: `{"action":"avoid-disconnect"}`, `{"action":"own-calls","subscribe":true}` | websocket, websocket-reference | – |
| Gesprächszustand | WS-Push | `{"action":"call-state","calls":[…]}` = **vollständige** Liste | websocket-reference | – |

## Abbildung des Call-Objekts

| Vodia-Feld | Verwendung |
|---|---|
| `id` (Zahl oder String) | PBX-Call-ID → wird intern auf eine lokale Call-ID (`c000001`) abgebildet |
| `from` / `to` (SIP-URI) | Richtung: Ist der User-Part von `from` die eigene Nebenstelle, ist das Gespräch **ausgehend**. Ist es der von `to`, ist es **eingehend**. |
| `from-number`, `from-name` | Caller-ID bei eingehenden Gesprächen |
| `to-number`, `to-name` | Gegenstelle bei ausgehenden Gesprächen |
| `state` | `alerting`, `early` → Alerting (Ringback bzw. Offering); `connected`, `confirmed` → Connected; enthält `hold` → Held (**nicht dokumentiert**, defensive Abbildung); alles andere → Setup |

Untrusted Input: Felder werden auf 256 Zeichen gekürzt, höchstens 64 Gespräche pro Snapshot ausgewertet, Nachrichten über 1 MiB verworfen. Fehlerhafte Objekte werden übersprungen.

## Normalisierte Zustände

```
            ┌─ Dialing ─ Ringback ─┐
Idle ───────┤                      ├─ Connected ⇄ OnHold ─(Transferring)─┐
            └─ Offering ───────────┘                                      ├─ Disconnected (terminal)
                    (jeder Zustand) ──────────────────────────────────────┘
```

* Doppelte Ereignisse → `Duplicate`, ohne Benachrichtigung.
* Verspätete Ereignisse, die zurückspringen würden (Connected → Ringback) → `Stale`, ignoriert.
* Ereignisse für bereits beendete Gespräche erwecken sie nicht wieder.
* Ein Gespräch, das im Snapshot fehlt, gilt als beendet. Das deckt auch PBX-Neustart und Ausfall während eines Gesprächs ab (Resynchronisierung).
* REST-Snapshots, die während eines WebSocket-Pushs unterwegs waren, werden verworfen (Epoch-Zähler).

## Click-to-Dial-Korrelation

Ein lokaler Wählauftrag (`Dialing`) wird dem ersten PBX-Gespräch zugeordnet, dessen Gegenstellen-Nummer passt. Toleriert werden `+43…`, `0043…` und `0…`. Die Richtung ist dabei egal, denn Vodia ruft beim Click-to-Dial zuerst das eigene Telefon an. Taucht innerhalb von 30 s kein Gespräch auf, wird der Auftrag mit `Failed` beendet. Ein Auflegen während des Aufbaus wird vorgemerkt und ausgeführt, sobald die PBX das Gespräch meldet.

## Offene Verifikationen mit echter Anlage

1. Darf ein reines Benutzerkonto Liste, Wählen und WebSocket nutzen (B1)?
2. Wie sehen die Call-Objekte während Click-to-Dial genau aus (B2)?
3. Antwortformate von GET/POST `calls` (B3)
4. Gibt es einen Haltezustand im `state`-Feld?
5. CSTA-Transport und -Authentifizierung (B4)

## Anmeldung nach dem PBX-Update auf 70.9 vom 2026-11-20 (Test-Anlage)

* `get-password` liefert `{id, challenge, timeout}`. Ein `algorithm` gibt es nicht mehr.
* Die neue Anmeldeseite `custom/pbx-login-form.js` hasht das Passwort immer mit MD5: `hash = sha256(konto:md5(passwort):challenge)`.
* Fehler kommen als `{error: "password" | "totp" | …, retry?}`. Ist die Anlage gesperrt, antwortet sie mit HTTP 429 und `Retry-After`.
* Treiber ab 0.4.15: Bei `algorithm` "1x" (Vodia 70.x) wird das Passwort im Klartext verwendet. Bei "2x" oder ohne `algorithm` wird es mit MD5 gehasht. Alle drei Varianten deckt ein Test gegen die Mock-PBX ab.
