#!/usr/bin/env bash
# Install the Leo Access backup cycle on a Debian/Ubuntu server.
# Dry-run by default. Use --apply to copy files and enable the systemd timer.
set -euo pipefail

APPLY=0
[[ "${1:-}" == "--apply" ]] && APPLY=1
APP_ROOT="${LEO_APP_ROOT:-/opt/leoaccess}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TARGET_DIR="${LEO_SCRIPT_DIR:-/usr/local/lib/leoaccess}"
ENV_DIR="/etc/leoaccess"
ENV_FILE="${ENV_DIR}/backup.env"
PASS_FILE="${ENV_DIR}/backup-passphrase"

run() {
    if [[ "$APPLY" -eq 1 ]]; then
        "$@"
    else
        printf 'DRY-RUN:'
        printf ' %q' "$@"
        printf '\n'
    fi
}

install_file() {
    local source="$1" target="$2" mode="$3"
    if [[ "$APPLY" -eq 1 ]]; then
        install -m "$mode" -o root -g root "$source" "$target"
    else
        echo "DRY-RUN: install -m $mode $source $target"
    fi
}

echo "Leo Access backup automation installer (APPLY=${APPLY})"
run install -d -m 755 -o root -g root "$TARGET_DIR"
run install -d -m 755 -o postgres -g postgres "/var/backups/leoaccess/postgres"
run install -d -m 750 -o root -g postgres "$ENV_DIR"

install_file "${SCRIPT_DIR}/Invoke-LeoAccessBackupCycle.sh" "${TARGET_DIR}/Invoke-LeoAccessBackupCycle.sh" 755
install_file "${SCRIPT_DIR}/Rotate-LeoAccessBackups.py" "${TARGET_DIR}/Rotate-LeoAccessBackups.py" 755
install_file "${SCRIPT_DIR}/leoaccess-backup.service" "/etc/systemd/system/leoaccess-backup.service" 644
install_file "${SCRIPT_DIR}/leoaccess-backup.timer" "/etc/systemd/system/leoaccess-backup.timer" 644

if [[ -f "$ENV_FILE" ]]; then
    echo "KEEP existing $ENV_FILE"
else
    install_file "${SCRIPT_DIR}/backup.env.example" "$ENV_FILE" 640
fi

if [[ ! -f "$PASS_FILE" ]]; then
    echo "MISSING $PASS_FILE"
    echo "Create it with the existing backup passphrase, owned root:postgres mode 640."
    echo "The local recovery copy is Configuration/backup-passphrase.txt."
else
    echo "FOUND $PASS_FILE"
fi

if [[ "$APPLY" -eq 1 ]]; then
    chown root:postgres "$ENV_FILE" "$PASS_FILE" 2>/dev/null || true
    chmod 640 "$ENV_FILE" "$PASS_FILE" 2>/dev/null || true
    systemctl daemon-reload
    systemctl enable --now leoaccess-backup.timer
    systemctl list-timers leoaccess-backup.timer --no-pager
else
    echo "DRY-RUN: systemctl daemon-reload && systemctl enable --now leoaccess-backup.timer"
fi

echo "Install complete. Run one manual cycle with:"
echo "  sudo systemctl start leoaccess-backup.service"
echo "  sudo journalctl -u leoaccess-backup.service -n 100 --no-pager"
echo "  sudo jq . ${APP_ROOT}/backups/postgres/backup-status.json"
