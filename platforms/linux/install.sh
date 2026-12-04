#!/bin/sh
# Per-user installation from the tar.gz (no root needed). Installs to ~/.local.
set -eu
here="$(cd "$(dirname "$0")" && pwd)"
lib="$HOME/.local/lib/vodia-cti"
bin="$HOME/.local/bin"
mkdir -p "$lib" "$bin" "$HOME/.config/systemd/user" "$HOME/.local/share/applications"
install -m 0755 "$here/vodia-cti" "$here/vodia-cti-agent" "$lib/"
ln -sf "$lib/vodia-cti" "$bin/vodia-cti"
sed "s#/opt/vodia-cti/#$lib/#" "$here/vodia-cti-agent.service" > "$HOME/.config/systemd/user/vodia-cti-agent.service"
sed "s#/opt/vodia-cti/#$lib/#" "$here/vodia-cti-tel.desktop" > "$HOME/.local/share/applications/vodia-cti-tel.desktop"
command -v systemctl >/dev/null && systemctl --user daemon-reload || true
command -v secret-tool >/dev/null || echo "WARNING: secret-tool not found - install libsecret-tools (Debian/Ubuntu) or libsecret (Fedora)."
echo "Installed to $lib. Next: $bin/vodia-cti setup && systemctl --user enable --now vodia-cti-agent"
