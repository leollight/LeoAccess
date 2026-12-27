#!/usr/bin/env bash
set -euo pipefail

# Installs the narrowly scoped OS-cache cleanup helper and the sudoers rule that
# lets the leoaccess backend run only this helper without a password.
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
install -m 0750 -o root -g root \
    "${SCRIPT_DIR}/leoaccess-system-clean.sh" \
    /usr/local/sbin/leoaccess-system-clean
cat > /etc/sudoers.d/leoaccess-storage-clean <<'EOF'
leoaccess ALL=(root) NOPASSWD: /usr/local/sbin/leoaccess-system-clean
EOF
chmod 0440 /etc/sudoers.d/leoaccess-storage-clean
visudo -cf /etc/sudoers.d/leoaccess-storage-clean
echo "Installed /usr/local/sbin/leoaccess-system-clean and sudoers rule."
