#!/usr/bin/env bash
# LEGACY GPG workflow. The installed automation uses OpenSSL and restore verification:
#   scripts/ops/Invoke-LeoAccessBackupCycle.sh
# Keep this script only for sites that still have an existing GPG recipient/key.
# Encrypted PostgreSQL backup with retention and integrity verification.
# Nothing outside LEO_BACKUP_DIR is modified. Run from a systemd timer or cron.
set -euo pipefail

DB_NAME="${LEO_DB_NAME:-leoaccess_prod}"
BACKUP_DIR="${LEO_BACKUP_DIR:-/opt/leoaccess/backups/postgres}"
GPG_RECIPIENT="${LEO_BACKUP_GPG_RECIPIENT:?Set LEO_BACKUP_GPG_RECIPIENT to the public-key recipient}"
RETENTION_DAYS="${LEO_BACKUP_RETENTION_DAYS:-30}"
OFFHOST_REMOTE="${LEO_BACKUP_REMOTE:-}"
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
BASE="${DB_NAME}-${STAMP}.dump"
TMP="${BACKUP_DIR}/.${BASE}.tmp"
DUMP="${BACKUP_DIR}/${BASE}.gpg"

install -d -m 750 -o postgres -g postgres "$BACKUP_DIR" 2>/dev/null || mkdir -p "$BACKUP_DIR"
cd "$BACKUP_DIR"

cleanup() { rm -f "$TMP" "${TMP}.gpg"; }
trap cleanup EXIT

echo "[backup] dumping ${DB_NAME}"
pg_dump --format=custom --no-owner --no-privileges --file="$TMP" "$DB_NAME"
pg_restore --list "$TMP" >/dev/null

echo "[backup] encrypting to ${GPG_RECIPIENT}"
gpg --batch --yes --trust-model always --encrypt --recipient "$GPG_RECIPIENT" \
    --output "${TMP}.gpg" "$TMP"
mv "${TMP}.gpg" "$DUMP"
sha256sum "$DUMP" > "${DUMP}.sha256"
chmod 640 "$DUMP" "${DUMP}.sha256"

echo "[backup] verifying encrypted archive"
gpg --batch --quiet --decrypt "$DUMP" | pg_restore --list >/dev/null

# Keep all backups for RETENTION_DAYS, then prune matching files only.
find "$BACKUP_DIR" -maxdepth 1 -type f -name "${DB_NAME}-*.dump.gpg" -mtime "+${RETENTION_DAYS}" -print -delete
find "$BACKUP_DIR" -maxdepth 1 -type f -name "${DB_NAME}-*.dump.gpg.sha256" -mtime "+${RETENTION_DAYS}" -print -delete

if [[ -n "$OFFHOST_REMOTE" ]]; then
    echo "[backup] copying to ${OFFHOST_REMOTE}"
    rclone copy "$DUMP" "$OFFHOST_REMOTE" --checksum
    rclone copy "${DUMP}.sha256" "$OFFHOST_REMOTE" --checksum
fi

echo "[backup] complete: $DUMP"
