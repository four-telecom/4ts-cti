#!/bin/sh
# Removes a per-user installation made by install.sh. Configuration (~/.config/vodia-cti) is kept;
# delete the stored password first with: vodia-cti credentials delete
set -u
command -v systemctl >/dev/null && systemctl --user disable --now vodia-cti-agent 2>/dev/null
rm -f "$HOME/.config/systemd/user/vodia-cti-agent.service" "$HOME/.local/share/applications/vodia-cti-tel.desktop" "$HOME/.local/bin/vodia-cti"
rm -rf "$HOME/.local/lib/vodia-cti"
command -v systemctl >/dev/null && systemctl --user daemon-reload 2>/dev/null
echo "Removed. Configuration in ~/.config/vodia-cti was kept."
