#!/usr/bin/env bash
# Create a 4 GB swap file and conservative memory-pressure settings. Run as root, after approval.
set -euo pipefail

SWAP_FILE="${LEO_SWAP_FILE:-/swapfile}"
SWAP_SIZE="${LEO_SWAP_SIZE:-4G}"

if [[ "$(id -u)" -ne 0 ]]; then
    echo "Run as root." >&2
    exit 1
fi

if swapon --show=NAME --noheadings | grep -qx "$SWAP_FILE"; then
    echo "$SWAP_FILE is already active."
else
    if [[ ! -f "$SWAP_FILE" ]]; then
        fallocate -l "$SWAP_SIZE" "$SWAP_FILE" || dd if=/dev/zero of="$SWAP_FILE" bs=1M count=4096 status=progress
        chmod 600 "$SWAP_FILE"
        mkswap "$SWAP_FILE"
    fi
    swapon "$SWAP_FILE"
    grep -q "^${SWAP_FILE} " /etc/fstab || echo "${SWAP_FILE} none swap sw 0 0" >> /etc/fstab
fi

cat >/etc/sysctl.d/99-leoaccess-memory.conf <<'EOF'
vm.swappiness = 10
vm.vfs_cache_pressure = 50
EOF
sysctl --system >/dev/null

echo "Swap active:"
swapon --show
free -h
