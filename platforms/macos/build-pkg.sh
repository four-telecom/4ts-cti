#!/bin/sh
# Builds a macOS installer package (.pkg) from an extracted tar.gz. Must run ON A MAC (pkgbuild).
#   ./build-pkg.sh <extracted vodia-universal-cti dir> <version> [arm64|x86_64]
# The pkg installs the binaries to /Library/Application Support/VodiaCti/payload; the postinstall
# script then runs install.sh for the logged-in console user. For distribution, sign with a
# "Developer ID Installer" certificate (productsign) and notarise (xcrun notarytool) - see INSTALL.md.
set -eu
src="$1"; version="$2"; arch="${3:-arm64}"
work="$(mktemp -d)"
mkdir -p "$work/root/Library/Application Support/VodiaCti/payload" "$work/scripts"
cp -R "$src/." "$work/root/Library/Application Support/VodiaCti/payload/"
cat > "$work/scripts/postinstall" <<'EOF'
#!/bin/sh
user="$(stat -f %Su /dev/console)"
[ -n "$user" ] && [ "$user" != "root" ] && sudo -u "$user" "/Library/Application Support/VodiaCti/payload/install.sh"
exit 0
EOF
chmod 0755 "$work/scripts/postinstall"
pkgbuild --root "$work/root" --scripts "$work/scripts" --identifier com.vodia-universal-cti \
    --version "$version" --install-location / "vodia-universal-cti-$version-macos-$arch.pkg"
rm -rf "$work"
