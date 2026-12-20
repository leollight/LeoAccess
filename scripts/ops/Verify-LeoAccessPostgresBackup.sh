#!/usr/bin/env bash
# LEGACY GPG restore check. The installed cycle verifies each backup automatically:
#   scripts/ops/Invoke-LeoAccessBackupCycle.sh
# Restore a selected encrypted backup into a temporary database and verify core rows.
# Never touches the live database. Requires a .pgpass or PG* environment with CREATE DATABASE.
set -euo pipefail

BACKUP_FILE="${1:?Usage: $0 /path/to/leoaccess_prod-*.dump.gpg}"
SOURCE_DB="${LEO_DB_NAME:-leoaccess_prod}"
VERIFY_DB="leoaccess_restore_verify_$(date -u +%Y%m%d%H%M%S)"
TMP_DIR="$(mktemp -d /tmp/leoaccess-restore-XXXXXX)"
DUMP="${TMP_DIR}/restore.dump"

cleanup() {
    dropdb --if-exists "$VERIFY_DB" >/dev/null 2>&1 || true
    rm -rf "$TMP_DIR"
}
trap cleanup EXIT

echo "[verify] decrypting $BACKUP_FILE"
gpg --batch --quiet --decrypt "$BACKUP_FILE" > "$DUMP"
pg_restore --list "$DUMP" >/dev/null

echo "[verify] restoring into ${VERIFY_DB}"
createdb "$VERIFY_DB"
pg_restore --no-owner --no-privileges --dbname="$VERIFY_DB" "$DUMP" >/dev/null

echo "[verify] comparing core row counts"
for table in users devices sessions audit_events enrolment_tokens; do
    live="$(psql -At -d "$SOURCE_DB" -c "select count(*) from ${table}" 2>/dev/null || echo 0)"
    restored="$(psql -At -d "$VERIFY_DB" -c "select count(*) from ${table}" 2>/dev/null || echo 0)"
    printf '  %-20s live=%-12s restored=%-12s\n' "$table" "$live" "$restored"
    if [[ "$restored" -lt "$live" ]]; then
        echo "[verify] FAIL: ${table} restored ${restored} < live ${live}" >&2
        exit 2
    fi
done

echo "[verify] PASS: ${BACKUP_FILE}"
