#!/bin/sh
# Removes the per-user installation. Configuration is kept; remove the stored password first with:
#   vodia-cti credentials delete
set -u
label="com.vodia-universal-cti.agent"
launchctl bootout "gui/$(id -u)/$label" 2>/dev/null
rm -f "$HOME/Library/LaunchAgents/$label.plist"
[ -L /usr/local/bin/vodia-cti ] && rm -f /usr/local/bin/vodia-cti
rm -rf "$HOME/Library/Application Support/VodiaCti/bin"
echo "Removed. Configuration in ~/Library/Application Support/VodiaCti was kept."
