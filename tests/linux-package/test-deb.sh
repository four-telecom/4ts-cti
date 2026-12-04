#!/bin/sh
# End-to-end test of the .deb in a clean Debian container (no systemd: the agent is started directly).
#   docker run --rm -v <dist>:/dist:ro -v <mock-linux-x64>:/mock:ro debian:12 sh /src/tests/linux-package/test-deb.sh
set -eu
step() { echo "=== $*"; }
apt-get update -qq >/dev/null
step "install package (+ keyring for the Secret Service)"
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq /dist/vodia-universal-cti_*_amd64.deb dbus gnome-keyring >/dev/null
dpkg -s vodia-universal-cti | grep -E '^(Status|Version)'
ls -l /usr/bin/vodia-cti /opt/vodia-cti /usr/lib/systemd/user/vodia-cti-agent.service

useradd -m tester
cat > /tmp/run.sh <<'EOF'
set -eu
step() { echo "=== $*"; }
export LANG=de_DE.UTF-8
# Unlocked login keyring inside a private D-Bus session (what a desktop session provides).
printf 'keyring-test' | gnome-keyring-daemon --unlock --components=secrets >/dev/null
export XDG_RUNTIME_DIR=/tmp/xdg && mkdir -p -m 0700 $XDG_RUNTIME_DIR

/mock/Vodia.Cti.MockPbx --port 18080 --domain example.com --extension 101 --vodia70 > /tmp/mock.log 2>&1 &
# Wait for the password line itself (ASP.NET prints "listening on" earlier than the mock's own lines).
for i in $(seq 1 80); do grep -q "password (this run only)" /tmp/mock.log && break; sleep 0.25; done
pw="$(sed -n 's/.*password (this run only): \([^ ]*\).*/\1/p' /tmp/mock.log)"
[ -n "$pw" ] || { echo "mock PBX did not start"; cat /tmp/mock.log; exit 1; }

step "agent starts without configuration and waits"
/opt/vodia-cti/vodia-cti-agent > /tmp/agent.log 2>&1 &
sleep 3
vodia-cti status || true

step "configuration + password (Secret Service)"
vodia-cti config init --server http://127.0.0.1:18080 --domain example.com --extension 101
printf '%s\n' "$pw" | vodia-cti credentials set
secret-tool search service vodia-cti 2>/dev/null | grep -E '^(label|attribute.service)' || true
vodia-cti test-connection

step "agent picks up the configuration"
for i in $(seq 1 30); do vodia-cti status 2>/dev/null | grep -q '^CONNECTED' && break; sleep 1; done
vodia-cti status
step "dial via agent"
vodia-cti dial 0123456789 --yes
sleep 2
vodia-cti calls
step "agent log"
tail -n 6 ~/.config/vodia-cti/logs/agent-*.log
EOF
chmod 0755 /tmp/run.sh
su tester -c "dbus-run-session -- sh /tmp/run.sh"

step "remove package"
apt-get remove -y -qq vodia-universal-cti >/dev/null
test ! -e /usr/bin/vodia-cti && test ! -e /opt/vodia-cti/vodia-cti && echo "removed cleanly"
echo "DEB TEST PASSED"
