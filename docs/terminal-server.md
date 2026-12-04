# Terminalserver / mehrere Benutzer (ab 0.4.0)

Auf einem Terminalserver (RDS) oder einem Rechner mit mehreren Benutzern stellt **ein** TSP **mehrere TAPI-Leitungen** bereit, eine pro Nebenstelle. Ein Agent-Dienst hält für jede Nebenstelle eine eigene PBX-Verbindung. Das ist das Einsatzszenario, das andere Hersteller „MultiTAPI“ nennen.

## Einrichtung

Taskleisten-Symbol → **Einrichtung** → Modus **Terminalserver / mehrere Benutzer**:

1. Adresse der Telefonanlage und Domain (Mandant).
2. **Admin-Login** der PBX (Domain- oder System-Admin). Er ist nötig, weil der Dienst für alle Nebenstellen im Namen der Benutzer handelt (`pbx.auth = adminDelegatedSession`). Die Web-Passwörter der einzelnen Nebenstellen werden nicht gebraucht.
3. Tabelle **Windows-Benutzer → Nebenstelle → Leitungsname**. Benutzer werden als `DOMÄNE\name`, `name@domäne` oder SID eingegeben und beim Speichern aufgelöst. Einer Nebenstelle können mehrere Benutzer zugeordnet werden.
4. Verbindungstest für **jede** Nebenstelle, dann Speichern. Der Assistent schreibt die Konfiguration und die TSP-Registry und startet den Telefondienst neu, wenn sich die Leitungen geändert haben.

## Konfiguration

```jsonc
{
  "pbx": { "server": "https://pbx.example.com", "domain": "pbx.example.com",
           "auth": "adminDelegatedSession", "username": "admin" },
  "lines": [
    { "extension": "205", "lineName": "Vodia 205 Müller", "userSids": ["S-1-5-21-…-1104"] },
    { "extension": "541", "userSids": ["S-1-5-21-…-1105", "S-1-5-21-…-1106"] }
  ]
}
```

* `lines` leer oder nicht vorhanden bedeutet den klassischen Einzelplatzmodus mit `pbx.extension`.
* Höchstens 500 Leitungen. Nebenstellen müssen eindeutig sein, und jede Leitung braucht mindestens eine SID.
* `lineName` ist optional. Der Standard lautet `Vodia Extension <ext>`.
* Der Assistent richtet den Terminalserver-Modus nur mit Admin-Login ein. Mit `userSession` in der Datei würde jede Leitung mit `username` bzw. ihrer Nebenstelle angemeldet, aber alle mit **demselben** gespeicherten Passwort. Das ist nicht empfohlen und nicht getestet.

TSP-Registry `HKLM\SOFTWARE\Vodia\UniversalCti`: `Lines` (DWORD, Anzahl), `Extension<i>` und `LineName<i>` (i = 0 … n-1). Ohne `Lines` gilt der Einzelplatzmodus mit `Extension` und `LineName`. Der TSP liest die Werte beim Start des Telefondienstes.

## Wer sieht welche Leitung?

| Zugang | Sichtbare Leitungen | Durchsetzung |
|---|---|---|
| Taskleisten-App, `vodia-cti` (Control-Pipe `VodiaCti.Control.v1`) | nur die Nebenstellen, denen die SID des angemeldeten Windows-Benutzers zugeordnet ist | Agent: Identität des Pipe-Clients (`SECURITY_IDENTIFICATION`). Wählen, Auflegen und Ereignisse gibt es nur für eigene Leitungen. Fremde Call-IDs werden mit `NOTFOUND` beantwortet. |
| TAPI-Anwendungen (über TapiSrv → TSP-Pipe `VodiaCti.Tsp.v1`) | **alle** Leitungen | keine durch den TSP |

**Wichtige Einschränkung:** TSPI übergibt dem TSP keine Benutzeridentität. TapiSrv läuft für alle Sitzungen als ein Dienst, deshalb sieht eine TAPI-Anwendung in jeder RDS-Sitzung grundsätzlich alle Leitungen dieses Providers. Microsoft dokumentiert eine Zuordnung von Leitungen zu Benutzern über die Telefonie-Verwaltung (`tapimgmt.msc`) nur für Remote-TAPI-Clients, nicht für lokale RDS-Sitzungen. Wir setzen hier keine undokumentierten Registry-Eingriffe ein. Daraus folgt:

* TAPI-Anwendungen (CRM, ERP, Outlook-Wählhilfe) müssen pro Benutzer auf **die richtige Leitung** konfiguriert werden. Meist geschieht das über den Leitungsnamen, z. B. „Vodia 205 Müller“.
* Wer eine strikte Trennung zwischen Benutzern braucht, nutzt die Taskleisten-App, die CLI oder `tel:`-Links. Diese Wege laufen über die Control-Pipe und sind pro Benutzer abgesichert.

## Schutzmaßnahmen

* Rate-Limit für Wählvorgänge **pro Leitung**: Ein Benutzer kann die Leitungen anderer nicht ausbremsen.
* Höchstens 64 gleichzeitige IPC-Clients.
* Die ACL der Control-Pipe umfasst die SIDs aller Leitungen, `ipc.allowedUserSids`, SYSTEM und Administratoren.
* Das Admin-Passwort liegt wie gewohnt DPAPI-verschlüsselt (`LocalMachine`) mit Datei-ACL vor, nie in der Konfiguration.
* Der Anrufverlauf der Taskleisten-App liegt pro Benutzer (`%APPDATA%\VodiaCti\calls.dat`, DPAPI CurrentUser) und ist für andere Benutzer des Servers nicht lesbar.

## Teststand

| Was | Art | Ergebnis |
|---|---|---|
| Zwei Nebenstellen, Benutzer nur für 101 berechtigt: sieht nur 101, kann 102 weder wählen noch auflegen, bekommt keine Ereignisse von 102; die TSP-Pipe sieht beide | **Simulation** (echte Named Pipe, Mock-PBX mit Admin-Login) | ✅ |
| Konfiguration und Planer (`lines`, Validierung, `ForLine`, Assistent-Plan) | Unit | ✅ |
| Einzelplatzmodus nach dem Upgrade auf 0.4.0 gegen die echte PBX (Nebenstelle 205) | real, Windows 10 | ✅ verbunden, TAPI-Leitung vorhanden |
| Echter Terminalserver (RDS, mehrere gleichzeitige Sitzungen), mehrere Nebenstellen an der echten PBX, Admin-Login an der echten PBX, Bedienung des Assistenten im Terminalserver-Modus, Windows Server | – | ❌ **nicht getestet** |
