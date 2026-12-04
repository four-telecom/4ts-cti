#!/bin/sh
# Install / start / remove test of the .rpm in a clean Fedora container.
set -u
dnf install -y -q /dist/vodia-universal-cti-*-1.x86_64.rpm >/dev/null 2>&1 || { echo "install failed"; exit 1; }
rpm -q vodia-universal-cti
echo "requires: $(rpm -qR vodia-universal-cti | grep -v -e rpmlib -e /bin/sh | tr '\n' ' ')"
mkdir -p /tmp/x
XDG_RUNTIME_DIR=/tmp/x timeout 4 /opt/vodia-cti/vodia-cti-agent --config /tmp/none.json >/dev/null 2>&1
rc=$?
echo "agent exit code $rc (124 = still running after 4 s, i.e. waiting for its configuration)"
[ "$rc" = 124 ] || exit 1
dnf remove -y -q vodia-universal-cti >/dev/null 2>&1
if [ ! -e /opt/vodia-cti/vodia-cti ] && ! rpm -q vodia-universal-cti >/dev/null 2>&1; then echo "RPM TEST PASSED"; else echo "RPM TEST FAILED"; exit 1; fi
