# Code-Signatur (Windows)

Ohne Signatur blockiert Windows 11 die Installation je nach Einstellung:

* **SmartScreen** („Der Computer wurde durch Windows geschützt“): lässt sich pro Datei mit „Weitere Informationen“ → „Trotzdem ausführen“ übergehen.
* **Intelligente App-Steuerung** (Smart App Control): kennt keine Ausnahme für einzelne Programme.

Abhilfe schafft eine Authenticode-Signatur mit einem vertrauenswürdigen Zertifikat. Ein selbst erstelltes Zertifikat genügt nicht.

## Was signiert wird

`scripts/package-windows.ps1` signiert in dieser Reihenfolge:

1. die fünf Programme im Paket: `vodia-cti-agent.exe`, `VodiaCtiTray.exe`, `vodia-cti.exe`, `vodia-tspsetup.exe` und den TAPI-Treiber `vodiacti.tsp`. Das geschieht, **bevor** sie ins MSI kommen, denn die Intelligente App-Steuerung prüft jede Datei einzeln.
2. danach das MSI selbst. Die Beschreibung „4TS CTI für Vodia“ erscheint im UAC-Dialog.

Jede Signatur bekommt einen RFC-3161-**Zeitstempel**. So bleibt sie gültig, auch wenn das Zertifikat später abläuft. Nach dem Signieren prüft das Skript jede Datei: Signatur vorhanden, richtiges Zertifikat, Zeitstempel vorhanden, Windows vertraut ihr. Schlägt eine Prüfung fehl, bricht der Build ab.

Ohne konfiguriertes Zertifikat baut das Skript wie bisher ein **unsigniertes** Paket und gibt eine Warnung aus.

## Möglichkeit 1: Zertifikat im Windows-Zertifikatspeicher (OV/EV, auch USB-Token)

1. Ein Code-Signing-Zertifikat bei einer Zertifizierungsstelle kaufen, die im Microsoft Trusted Root Program ist (z. B. Sectigo, DigiCert, GlobalSign). Seit 2023 liegen die Schlüssel auf einem Hardware-Token oder in einem Cloud-HSM.
2. Token anstecken bzw. Zertifikat einrichten. Es muss unter „Eigene Zertifikate“ des Benutzers (`CurrentUser\My`) oder des Computers (`LocalMachine\My`) erscheinen, mit privatem Schlüssel.
3. Den Fingerabdruck ablesen:
   ```powershell
   Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Select-Object Subject, Thumbprint, NotAfter
   ```
4. Bauen:
   ```powershell
   .\scripts\package-windows.ps1 -SignThumbprint 0123456789ABCDEF0123456789ABCDEF01234567
   ```
   Alternativ die Umgebungsvariable `VODIA_SIGN_THUMBPRINT` setzen. Zeitstempel-Server: Standard ist `http://timestamp.digicert.com`; die Stelle, die das Zertifikat ausgestellt hat, nennt meist einen eigenen (`-TimestampUrl`).

Bei einem Token kann pro Datei eine PIN-Abfrage erscheinen, je nach Treiber auch nur einmal pro Sitzung.

## Möglichkeit 2: Microsoft Azure Artifact Signing (früher „Trusted Signing“)

Der Signierdienst von Microsoft wird monatlich abgerechnet und ersetzt den Token. Die Firmenidentität wird vorab geprüft. Preise und Verfügbarkeit für Österreich bitte im Azure-Portal prüfen.

1. In Azure ein Artifact-Signing-Konto und ein Zertifikatprofil (Public Trust) anlegen und die Identitätsprüfung abschließen.
2. Die „Artifact Signing Client Tools“ installieren. Darin liegt `Azure.CodeSigning.Dlib.dll`.
3. Außerhalb des Repositorys eine `metadata.json` anlegen (sie enthält kein Geheimnis):
   ```json
   {
     "Endpoint": "https://weu.codesigning.azure.net",
     "CodeSigningAccountName": "<konto>",
     "CertificateProfileName": "<profil>"
   }
   ```
4. Anmelden (z. B. `az login`) und bauen:
   ```powershell
   .\scripts\package-windows.ps1 -SignArtifactMetadata C:\signing\metadata.json -SignArtifactDlib "C:\…\Azure.CodeSigning.Dlib.dll"
   ```
   Alternativ `VODIA_SIGN_ARTIFACT_METADATA` und `VODIA_SIGN_ARTIFACT_DLIB` setzen. Zeitstempel-Server: `http://timestamp.acs.microsoft.com`.

## Hinweise

* **Keine Geheimnisse im Repository:** Fingerabdruck und `metadata.json` sind nicht geheim. Der private Schlüssel bleibt im Token bzw. im Signierdienst, die Azure-Anmeldung läuft über `az login` bzw. die Umgebung.
* **Reputation:** Auch signierte Software kann von der Intelligenten App-Steuerung zunächst blockiert werden. Windows prüft zusätzlich den Ruf der Software bei Microsoft, und der baut sich mit der Verbreitung auf. Die Signatur ist die Voraussetzung dafür.
* **Kontrolle nach dem Build:**
  ```powershell
  Get-AuthenticodeSignature dist\4TS-CTI-*.msi | Format-List Status, SignerCertificate, TimeStamperCertificate
  ```
  Der Status muss `Valid` sein. In der Ereignisanzeige zeigen Code-Integrity-Ereignisse 3076/3077, welche Datei die Intelligente App-Steuerung blockiert hat.
* **Test der Pipeline ohne echtes Zertifikat:** `-TestCertificate` mit einem selbst erstellten Zertifikat prüft nur, ob signiert und zeitgestempelt wurde, nicht ob Windows der Signatur vertraut. So getestet am 25.11.2026: alle fünf Programme und das MSI signiert, Zeitstempel von DigiCert, Testzertifikat danach gelöscht. Ein so signiertes Paket ist **nicht** zur Weitergabe gedacht.
