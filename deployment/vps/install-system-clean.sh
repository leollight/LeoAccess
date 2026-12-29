#!/usr/bin/env bash
set -euo pipefail

# Installs the narrowly scoped OS-cache cleanup helper behind a root-owned systemd
# socket. The unprivileged backend can request cleanup by connecting to
# /run/leoaccess-system-clean.sock; it no longer needs sudo or setuid privileges.
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
install -m 0750 -o root -g root \
    "${SCRIPT_DIR}/leoaccess-system-clean.sh" \
    /usr/local/sbin/leoaccess-system-clean
install -m 0644 -o root -g root \
    "${SCRIPT_DIR}/leoaccess-system-clean.socket" \
    /etc/systemd/system/leoaccess-system-clean.socket
install -m 0644 -o root -g root \
    "${SCRIPT_DIR}/leoaccess-system-clean@.service" \
    /etc/systemd/system/leoaccess-system-clean@.service

systemctl daemon-reload
systemctl enable --now leoaccess-system-clean.socket

# Remove the legacy passwordless sudo rule only after the socket is active.
if [[ -f /etc/sudoers.d/leoaccess-storage-clean ]]; then
    rm -f /etc/sudoers.d/leoaccess-storage-clean
fi

echo "Installed /usr/local/sbin/leoaccess-system-clean and systemd socket activation."
