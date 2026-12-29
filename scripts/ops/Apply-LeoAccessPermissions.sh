#!/usr/bin/env bash
# Apply least-privilege ownership and modes to the Leo Access application tree.
# Dry-run by default; pass --apply to change production. Run as root.
set -euo pipefail

APP_ROOT="${LEO_APP_ROOT:-/opt/leoaccess}"
DATA_ROOT="${LEO_DATA_ROOT:-/var/lib/leoaccess}"
OWNER="${LEO_APP_OWNER:-leoaccess:leoaccess}"
APPLY=0
[[ "${1:-}" == "--apply" ]] && APPLY=1

run() {
    if [[ "$APPLY" -eq 1 ]]; then
        "$@"
    else
        printf 'DRY-RUN: %q ' "$@"; printf '\n'
    fi
}

if [[ "$APPLY" -eq 1 && "$(id -u)" -ne 0 ]]; then
    echo "Run as root with --apply." >&2
    exit 1
fi

for path in \
    "$APP_ROOT/app" \
    "$DATA_ROOT" \
    "$DATA_ROOT/App_Data" \
    "$DATA_ROOT/App_Data/Releases" \
    "$DATA_ROOT/App_Data/ControllerPackage" \
    "$DATA_ROOT/App_Data/HostInstaller"
do
    [[ -d "$path" ]] || continue
    run chown -R "$OWNER" "$path"
    run find "$path" -type d -exec chmod 750 {} +
    run find "$path" -type f -exec chmod 640 {} +
    run find "$path" -type f \( -name '*.exe' -o -name '*.dll' -o -name '*.sh' \) -exec chmod 750 {} +
    run find "$path" -type f -name '*.json' -exec chmod 640 {} +
    run find "$path" -type f -name '*.zip' -exec chmod 640 {} +
done

# Top-level application root: backend reads/executes, group can traverse, others none.
run chown root:"${OWNER#*:}" "$APP_ROOT"
run chmod 750 "$APP_ROOT"

echo "Done. APPLY=$APPLY"
