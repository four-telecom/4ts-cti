# Kostenlose Code-Signatur über die SignPath Foundation – Schritt für Schritt

Dieses Repository ist für die Signatur über die [SignPath Foundation](https://signpath.org) vorbereitet:

| Bedingung der SignPath Foundation | Umsetzung im Repository |
|---|---|
| OSI-Lizenz für alle Bestandteile, keine Doppellizenz | Apache-2.0 ([LICENSE](../LICENSE)); alle mitgelieferten Fremdkomponenten MIT oder MS-RL ([THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)) |
| Keine proprietären Bestandteile | Nur eigener Quelltext und offene Bibliotheken. Logo und Namen sind Marken, aber kein Code ([TRADEMARKS.md](../TRADEMARKS.md)). |
| Funktion auf der Download-Seite beschrieben | [README.md](../README.md) |
| Seite „Code signing policy“ mit Pflichtsatz, Team-Rollen und Datenschutz | [CODE_SIGNING_POLICY.md](../CODE_SIGNING_POLICY.md); in der README verlinkt |
| Automatischer Build aus dem Repository, nur auf GitHub-eigenen Rechnern | [.github/workflows/release.yml](../.github/workflows/release.yml) |
| Gleicher Produktname und gleiche Version in allen signierten Dateien | `Directory.Build.props` und `vodiacti.rc`. Der Build bricht ab, wenn sie abweichen. In [.signpath/artifact-configurations/default.xml](../.signpath/artifact-configurations/default.xml) ist das erzwungen. |
| Deinstallation möglich | MSI über „Apps“ bzw. `msiexec /x`, beschrieben in der README |
| Keine unangekündigten Systemänderungen | Tabelle „What the installer changes on the system“ in der README |
| Bereits veröffentlicht | Erste Release ohne Signatur (Schritt 4) |

## 1. GitHub-Organisation einrichten

1. Auf github.com eine **Organisation** anlegen, z. B. `four-telecom`.
2. Unter *Settings → Authentication security* **„Require two-factor authentication“** einschalten. Die SignPath Foundation verlangt 2FA für alle Beteiligten.
3. Ein Team **`members`** anlegen (Entwickler und Prüfer). Die Rolle **Owner** haben die Freigeber (Approver).

## 2. Repository veröffentlichen

1. In der Organisation ein **öffentliches** Repository anlegen, z. B. `4ts-cti`.
2. Den Inhalt dieses Ordners hochladen. Die Build-Ordner `artifacts/` und `dist/` sind per `.gitignore` ausgeschlossen.
   ```powershell
   cd <Ordner dieses Projekts>
   git init -b main
   git add .
   git commit -m "4TS CTI für Vodia 0.4.29 – first open-source release"
   git remote add origin https://github.com/four-telecom/4ts-cti.git
   git push -u origin main
   ```
3. In [CODE_SIGNING_POLICY.md](../CODE_SIGNING_POLICY.md) steht bereits die Organisation `four-telecom` (zwei Links). Bei einem anderen Namen dort anpassen.
4. Unter *Settings → Branches* für `main` einen Schutz einrichten: Pull Request mit mindestens einer Prüfung, Status-Check „build“ muss grün sein.
5. Unter *Settings → Code security* die **„Private vulnerability reporting“** einschalten (verweist aus SECURITY.md).

## 3. Ersten Build prüfen

Nach dem Push läuft der Workflow **build** automatisch (*Actions*). Er muss grün werden.

Ausprobiert ist bisher nur der lokale Build; auf den Build-Rechnern von GitHub ist er noch nicht gelaufen. Die UI-Tests öffnen Fenster, und das funktioniert auf GitHubs Windows-Rechnern normalerweise. Falls nicht, kann der Schritt „UI tests“ in `build.yml` vorübergehend entfernt werden.

## 4. Erste Release (noch ohne Signatur)

```powershell
git tag v0.4.29
git push origin v0.4.29
```

Der Workflow **release** baut die MSI und veröffentlicht sie unter *Releases*, noch **unsigniert**, weil SignPath noch nicht eingerichtet ist. Der Tag muss zur Version in `Directory.Build.props` passen.

## 5. Bei der SignPath Foundation beantragen

Auf <https://signpath.org/apply> das Formular ausfüllen. Die Felder konnte ich vorab nicht einsehen; üblich sind:

* Projektname **4TS CTI für Vodia** und die Repository-Adresse;
* Lizenz **Apache-2.0**;
* Link auf die README und auf `CODE_SIGNING_POLICY.md`;
* Link auf die erste Release;
* Kontaktperson.

## 6. Nach der Zusage: SignPath einrichten

In SignPath (Organisation der SignPath Foundation für euer Projekt):

1. **Trusted Build System** „GitHub.com“ zur Organisation hinzufügen und mit dem Projekt verknüpfen.
2. **Projekt** anlegen (Slug z. B. `4ts-cti`) und das GitHub-Repository verbinden.
3. **Artifact Configuration** `default` mit dem Inhalt von [.signpath/artifact-configurations/default.xml](../.signpath/artifact-configurations/default.xml) anlegen. Dann mit der unsignierten MSI aus Schritt 4 **testen**: SignPath zeigt, welche Dateien es in der MSI findet. Die Pfadangaben `**/VodiaCtiTray.exe` usw. sind die Stelle, die ich nicht vorab prüfen konnte.
4. **Signing Policy** (Slug z. B. `release-signing`) mit Zertifikat der SignPath Foundation. Approver: die Owner aus Schritt 1.
5. Einen **CI-Benutzer** mit Einreichungsrecht (Submitter) anlegen und einen **API-Token** erzeugen.

In GitHub unter *Settings → Secrets and variables → Actions* eintragen:

| Art | Name | Wert |
|---|---|---|
| Secret | `SIGNPATH_API_TOKEN` | API-Token des CI-Benutzers |
| Variable | `SIGNPATH_ORGANIZATION_ID` | ID der SignPath-Organisation |
| Variable | `SIGNPATH_PROJECT_SLUG` | z. B. `4ts-cti` |
| Variable | `SIGNPATH_SIGNING_POLICY_SLUG` | z. B. `release-signing` |

## 7. Signierte Releases

1. Version erhöhen: in `Directory.Build.props` und in `platforms/windows/tapi-tsp/src/vodiacti.rc` (beide Stellen gleich).
2. Commit, Tag `v<Version>` pushen.
3. In SignPath die **Signieranfrage freigeben**. Jede Release braucht eine Freigabe von Hand, so verlangt es die SignPath Foundation.
4. Der Workflow prüft die Signatur und veröffentlicht die signierte MSI samt Prüfsummen.

## Offene Punkte

* **Markenname:** „Vodia“ wird nur als Hinweis auf die unterstützte Anlage verwendet ([TRADEMARKS.md](../TRADEMARKS.md)). Wer ganz sicher gehen will, informiert Vodia Networks vorab.
* **Actions-Versionen:** Die Workflows nutzen die Haupt-Versionen der Actions (`@v4`, `@v3`). Für noch mehr Schutz gegen manipulierte Actions kann man sie auf feste Commit-Prüfsummen umstellen.
* **Ruf bei Windows:** Auch signierte Software kann von der Intelligenten App-Steuerung anfangs blockiert werden, bis sich ihr Ruf bei Microsoft aufgebaut hat.
