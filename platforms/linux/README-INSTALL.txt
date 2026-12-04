4TS CTI für Vodia – Linux test build (unsigned)

Install (Debian/Ubuntu):   sudo apt install ./vodia-universal-cti_<version>_amd64.deb
Install (Fedora/RHEL):     sudo dnf install ./vodia-universal-cti-<version>-1.x86_64.rpm
Other distributions:       tar xzf vodia-universal-cti-<version>-linux-x64.tar.gz && ./vodia-universal-cti/install.sh

Then, as your normal user (NOT root):
  vodia-cti setup                                  # PBX address, extension, password, connection test
  systemctl --user enable --now vodia-cti-agent    # start the agent (the packages enable it for new logins)
  vodia-cti status
  vodia-cti dial <number>                          # asks for confirmation
  vodia-cti monitor                                # show call events
  xdg-mime default vodia-cti-tel.desktop x-scheme-handler/tel   # optional: tel: links

The password is stored in the desktop keyring (Secret Service, via secret-tool).
Logs: ~/.config/vodia-cti/logs/
Uninstall: sudo apt remove vodia-universal-cti | sudo dnf remove vodia-universal-cti | ./uninstall.sh
