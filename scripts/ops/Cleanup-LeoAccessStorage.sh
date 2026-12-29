#!/usr/bin/env bash
# Dry-run by default. Prints exact candidates and sizes; --apply deletes only the listed
# obsolete backups/staging files. Never removes the current app, current packages or latest backup.
set -euo pipefail

APP_ROOT="${LEO_APP_ROOT:-/opt/leoaccess}"
APP_DATA="${LEO_APP_DATA:-/var/lib/leoaccess/App_Data}"
APPLY=0
[[ "${1:-}" == "--apply" ]] && APPLY=1
if [[ "$APPLY" -eq 1 && "${LEO_CLEANUP_CONFIRM:-}" != "YES" ]]; then
    echo "Set LEO_CLEANUP_CONFIRM=YES to delete anything." >&2
    exit 1
fi

remove_path() {
    local path="$1"
    [[ -e "$path" ]] || return 0
    local size
    size="$(du -sh "$path" 2>/dev/null | awk '{print $1}')"
    if [[ "$APPLY" -eq 1 ]]; then
        echo "DELETE $size $path"
        rm -rf -- "$path"
    else
        echo "CANDIDATE $size $path"
    fi
}

echo "== /tmp obsolete staging =="
for path in \
    /tmp/leo-appdata-1198.tar.gz \
    /tmp/leoaccess-1194 \
    /tmp/ControllerPackage-1195-followup.tar.gz \
    /tmp/leo-hotfix-anycpu.zip \
    /tmp/leo-hotfix.zip \
    /tmp/leo-web-final-logo.tgz \
    /tmp/leo-web-logofix.tgz \
    /tmp/check \
    /tmp/leo-backend-1198.tar.gz
do
    remove_path "$path"
done
find /tmp -maxdepth 1 -type f -name 'LeoAccess.Backend.dll.20*' -print0 | while IFS= read -r -d '' path; do
    remove_path "$path"
done

echo "== superseded package backups =="
find "$APP_DATA" -maxdepth 2 -type d -name 'ControllerPackage.bak-*' -print0 | while IFS= read -r -d '' path; do
    remove_path "$path"
done
find "$APP_DATA/Releases" -maxdepth 1 -type f -name 'ControllerUpdate.zip.bak-*' -print0 | while IFS= read -r -d '' path; do
    remove_path "$path"
done

echo "== old application trees (keep newest one) =="
mapfile -t trees < <(find "$APP_ROOT" -maxdepth 1 -type d \
    \( -name 'app.prev-*' -o -name 'app.bak-*' -o -name 'app-backup-*' -o -name 'app-pre-*' \) \
    -printf '%T@ %p\n' | sort -nr | awk '{print $2}')
for ((i = 1; i < ${#trees[@]}; i++)); do
    remove_path "${trees[$i]}"
done
[[ ${#trees[@]} -gt 0 ]] && echo "KEEP newest rollback tree: ${trees[0]}"

echo "== database backup pruning =="
# The installed cycle performs policy-aware rotation. This manual fallback keeps the
# newest 14 matching dumps in either the legacy or automated directory.
for backup_dir in "$APP_ROOT/backups/postgres" "/var/backups/leoaccess/postgres"; do
    [[ -d "$backup_dir" ]] || continue
    find "$backup_dir" -maxdepth 1 -type f \
        \( -name 'leoaccess_prod-*.dump.gpg' -o -name 'leoaccess_prod-*.dump.enc' \) \
        -printf '%T@ %p\n' | sort -nr | awk 'NR>14 {print $2}' | while IFS= read -r path; do
        remove_path "$path"
    done
done

echo "Done. APPLY=$APPLY"
