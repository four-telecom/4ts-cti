# macOS (Phase 5 – geplant)

Die Engine und der Agent (`agent/Vodia.Cti.Agent`) sind plattformneutral (.NET 8, osx-arm64/osx-x64). Lokal kommunizieren sie über den Unix-Socket `~/.vodia-cti/vodia-cti/control.sock` bzw. `$XDG_RUNTIME_DIR`.

Offen:

* `MacKeychainCredentialStore` über Security.framework (`SecItemAdd`/`SecItemCopyMatching`) per P/Invoke. Der `security`-CLI scheidet aus, weil er das Passwort als Argument verlangt.
* launchd-Agent `~/Library/LaunchAgents/com.vodia-universal-cti.agent.plist`
* Menüleisten-App (Status, letzte Anrufe, Wählen) und Benachrichtigungen bei eingehenden Anrufen
* `tel:`-Handler (`CFBundleURLTypes`) und eine lokale Automatisierungsschnittstelle (AppleScript/Shortcuts)
* Signiertes und notarisiertes `.pkg`

TAPI existiert unter macOS nicht. Es wird kein Pseudo-Treiber gebaut.
