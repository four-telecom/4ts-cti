#!/bin/sh
# Builds Linux (.deb, .rpm, .tar.gz) and macOS (.tar.gz) packages from prebuilt self-contained binaries.
# Runs on Linux with dpkg-deb and rpmbuild (scripts/package-all.ps1 runs it in a debian:12 container).
#   package-unix.sh <version> <payload-root> <repo-root> <dist-dir>
# <payload-root>/<rid>/{vodia-cti,vodia-cti-agent} for rid in linux-x64 linux-arm64 osx-x64 osx-arm64
set -eu
version="$1"; payload="$2"; repo="$3"; dist="$4"
work="$(mktemp -d)"
mkdir -p "$dist"
lx="$repo/platforms/linux"; mac="$repo/platforms/macos"

for rid in linux-x64 linux-arm64; do
    case "$rid" in
        linux-x64) deb_arch=amd64; rpm_arch=x86_64 ;;
        linux-arm64) deb_arch=arm64; rpm_arch=aarch64 ;;
    esac
    src="$payload/$rid"

    # ---- filesystem tree shared by deb and rpm ----
    root="$work/root-$rid"
    install -d "$root/opt/vodia-cti" "$root/usr/bin" "$root/usr/lib/systemd/user" "$root/usr/share/applications" "$root/usr/share/doc/vodia-universal-cti"
    install -m 0755 "$src/vodia-cti" "$src/vodia-cti-agent" "$root/opt/vodia-cti/"
    ln -s /opt/vodia-cti/vodia-cti "$root/usr/bin/vodia-cti"
    install -m 0644 "$lx/vodia-cti-agent.service" "$root/usr/lib/systemd/user/"
    install -m 0644 "$lx/vodia-cti-tel.desktop" "$root/usr/share/applications/"
    install -m 0644 "$lx/README-INSTALL.txt" "$root/usr/share/doc/vodia-universal-cti/"

    # ---- .deb ----
    deb="$work/deb-$rid"
    cp -a "$root" "$deb"
    install -d "$deb/DEBIAN"
    size="$(du -sk "$deb" | cut -f1)"
    cat > "$deb/DEBIAN/control" <<EOF
Package: vodia-universal-cti
Version: $version
Architecture: $deb_arch
Maintainer: 4TS CTI für Vodia project <noreply@example.invalid>
Installed-Size: $size
Depends: libsecret-tools, ca-certificates, libssl3 | libssl3t64 | libssl1.1
Section: comm
Priority: optional
Description: CTI agent and command-line client for Vodia PBX extensions
 Controls an existing Vodia PBX extension (click-to-dial, call events, hang-up)
 from the desktop. Test build.
EOF
    cat > "$deb/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
if command -v systemctl >/dev/null 2>&1; then systemctl --global enable vodia-cti-agent.service >/dev/null 2>&1 || true; fi
echo "4TS CTI für Vodia installed. As your normal user run: vodia-cti setup && systemctl --user enable --now vodia-cti-agent"
EOF
    cat > "$deb/DEBIAN/prerm" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = remove ] && command -v systemctl >/dev/null 2>&1; then systemctl --global disable vodia-cti-agent.service >/dev/null 2>&1 || true; fi
EOF
    chmod 0755 "$deb/DEBIAN/postinst" "$deb/DEBIAN/prerm"
    dpkg-deb --root-owner-group --build "$deb" "$dist/vodia-universal-cti_${version}_${deb_arch}.deb" >/dev/null

    # ---- .rpm (prebuilt tree; no stripping: it would corrupt .NET single-file bundles) ----
    top="$work/rpm-$rid"
    install -d "$top/SPECS" "$top/RPMS" "$top/BUILD" "$top/BUILDROOT"
    cat > "$top/SPECS/vodia.spec" <<EOF
%global debug_package %{nil}
%global __strip /bin/true
%global __brp_strip /bin/true
%global _build_id_links none
Name: vodia-universal-cti
Version: $version
Release: 1
Summary: CTI agent and command-line client for Vodia PBX extensions
License: Proprietary
AutoReqProv: no
Requires: libsecret, ca-certificates, openssl-libs
%description
Controls an existing Vodia PBX extension (click-to-dial, call events, hang-up) from the desktop. Test build.
%install
cp -a $root/. %{buildroot}/
%post
command -v systemctl >/dev/null 2>&1 && systemctl --global enable vodia-cti-agent.service >/dev/null 2>&1 || :
%preun
[ "\$1" = 0 ] && command -v systemctl >/dev/null 2>&1 && systemctl --global disable vodia-cti-agent.service >/dev/null 2>&1 || :
%files
/opt/vodia-cti
/usr/bin/vodia-cti
/usr/lib/systemd/user/vodia-cti-agent.service
/usr/share/applications/vodia-cti-tel.desktop
%doc /usr/share/doc/vodia-universal-cti/README-INSTALL.txt
EOF
    rpmbuild --quiet --define "_topdir $top" --target "$rpm_arch" -bb "$top/SPECS/vodia.spec"
    cp "$top/RPMS/$rpm_arch/"*.rpm "$dist/"

    # ---- .tar.gz (per-user install, any distribution) ----
    t="$work/tar-$rid/vodia-universal-cti"
    install -d "$t"
    install -m 0755 "$src/vodia-cti" "$src/vodia-cti-agent" "$lx/install.sh" "$lx/uninstall.sh" "$t/"
    install -m 0644 "$lx/vodia-cti-agent.service" "$lx/vodia-cti-tel.desktop" "$lx/README-INSTALL.txt" "$t/"
    tar -C "$work/tar-$rid" --owner=0 --group=0 -czf "$dist/vodia-universal-cti-$version-$rid.tar.gz" vodia-universal-cti
done

for rid in osx-x64 osx-arm64; do
    t="$work/tar-$rid/vodia-universal-cti"
    install -d "$t"
    install -m 0755 "$payload/$rid/vodia-cti" "$payload/$rid/vodia-cti-agent" "$mac/install.sh" "$mac/uninstall.sh" "$mac/build-pkg.sh" "$t/"
    install -m 0644 "$mac/com.vodia-universal-cti.agent.plist" "$mac/README-INSTALL.txt" "$t/"
    tar -C "$work/tar-$rid" --owner=0 --group=0 -czf "$dist/vodia-universal-cti-$version-$rid.tar.gz" vodia-universal-cti
done

rm -rf "$work"
( cd "$dist" && sha256sum vodia-universal-cti* > SHA256SUMS-unix.txt )
ls -l "$dist"
