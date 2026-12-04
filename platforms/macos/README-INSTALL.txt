4TS CTI für Vodia – macOS test build (not signed with a Developer ID, not notarised)

Choose the archive for your Mac:  Apple Silicon (M1–M4) = osx-arm64,  Intel = osx-x64

  tar xzf vodia-universal-cti-<version>-osx-arm64.tar.gz
  cd vodia-universal-cti
  ./install.sh                     # per-user install, no sudo; starts the background agent (launchd)
  vodia-cti setup                  # PBX address, extension, password (stored in the login keychain), connection test
  vodia-cti status
  vodia-cti dial <number>          # asks for confirmation
  vodia-cti monitor                # show call events

On first use of the keychain macOS asks whether vodia-cti / vodia-cti-agent may access the item:
choose "Always Allow".
Logs: ~/Library/Application Support/VodiaCti/logs/
Uninstall: ./uninstall.sh

Not yet available on macOS: menu bar app, tel: link handler, notarised .pkg (see platforms/macos/build-pkg.sh).
