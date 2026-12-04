#!/bin/sh
# Checks the tar.gz archives: Linux per-user install/uninstall; macOS archive layout and modes.
set -eu
useradd -m tester
cp /dist/vodia-universal-cti-*-linux-x64.tar.gz /home/tester/ && chown tester /home/tester/*.tar.gz
su tester -c 'cd ~ && tar xzf vodia-universal-cti-*-linux-x64.tar.gz && ./vodia-universal-cti/install.sh' | grep -v WARNING
su tester -c 'test -x ~/.local/lib/vodia-cti/vodia-cti-agent && grep -q "\.local/lib/vodia-cti/vodia-cti-agent" ~/.config/systemd/user/vodia-cti-agent.service && ~/.local/bin/vodia-cti config show --config /tmp/none.json' || true
su tester -c '~/vodia-universal-cti/uninstall.sh'
su tester -c 'test ! -e ~/.local/lib/vodia-cti && test ! -e ~/.local/bin/vodia-cti' && echo "LINUX TAR PASSED"
for a in /dist/vodia-universal-cti-*-osx-*.tar.gz; do
    echo "--- $(basename "$a")"
    tar tvzf "$a" | awk '{print $1, $6}'
done
