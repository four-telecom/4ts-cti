#!/bin/sh
# 4TS CTI für Vodia – per-user installation on macOS (test build, not notarised). No sudo needed.
#   ./install.sh
# Installs to ~/Library/Application Support/VodiaCti/bin and registers a launchd user agent.
set -eu
here="$(cd "$(dirname "$0")" && pwd)"
base="$HOME/Library/Application Support/VodiaCti"
bin="$base/bin"
plist="$HOME/Library/LaunchAgents/com.vodia-universal-cti.agent.plist"
label="com.vodia-universal-cti.agent"

mkdir -p "$bin" "$base/logs" "$HOME/Library/LaunchAgents"
install -m 0755 "$here/vodia-cti" "$here/vodia-cti-agent" "$bin/"

# Downloaded files carry the quarantine attribute; unsigned arm64 binaries must be (ad-hoc) signed to run.
xattr -dr com.apple.quarantine "$bin" 2>/dev/null || true
codesign --force --sign - "$bin/vodia-cti" "$bin/vodia-cti-agent"

sed -e "s#__BIN__#$bin#g" -e "s#__BASE__#$base#g" "$here/com.vodia-universal-cti.agent.plist" > "$plist"
launchctl bootout "gui/$(id -u)/$label" 2>/dev/null || true
launchctl bootstrap "gui/$(id -u)" "$plist"

# Command-line access: symlink into /usr/local/bin when writable, otherwise print a PATH hint.
if [ -d /usr/local/bin ] && [ -w /usr/local/bin ]; then
    ln -sf "$bin/vodia-cti" /usr/local/bin/vodia-cti
    cli=vodia-cti
else
    cli="\"$bin/vodia-cti\""
    echo "Hint: add to PATH:  export PATH=\"$bin:\$PATH\""
fi
echo "Installed. The agent is running and waits for its configuration."
echo "Next:  $cli setup"
