#!/usr/bin/env bash
# Leo Access encrypted PostgreSQL backup cycle.
#
# Order matters: dump -> encrypt -> archive check -> restore into a temporary
# database -> promote -> optional offsite copy and verification -> retention.
# Deletion runs only after every validation step succeeds, and the last valid
# backup is always protected.
set -Eeuo pipefail

DB_NAME="${LEO_DB_NAME:-leoaccess_prod}"
BACKUP_DIR="${LEO_BACKUP_DIR:-/var/backups/leoaccess/postgres}"
PASS_FILE="${LEO_BACKUP_PASSPHRASE_FILE:-/etc/leoaccess/backup-passphrase}"
STATUS_FILE="${LEO_BACKUP_STATUS_FILE:-${BACKUP_DIR}/backup-status.json}"
REMOTE="${LEO_BACKUP_REMOTE:-}"
WEBHOOK="${LEO_BACKUP_WEBHOOK_URL:-}"
TAG="${LEO_BACKUP_TAG:-scheduled}"
DAILY_DAYS="${LEO_BACKUP_DAILY_DAYS:-3}"
WEEKLY_DAYS="${LEO_BACKUP_WEEKLY_DAYS:-14}"
MONTHLY_MONTHS="${LEO_BACKUP_MONTHLY_MONTHS:-2}"
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
BASE="${DB_NAME}-${STAMP}"
STARTED_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROTATE_SCRIPT="${LEO_BACKUP_ROTATE_SCRIPT:-${SCRIPT_DIR}/Rotate-LeoAccessBackups.py}"
TMP_DIR="$(mktemp -d /tmp/leoaccess-backup-XXXXXX)"
DUMP="${TMP_DIR}/${BASE}.dump"
VERIFY_DUMP="${TMP_DIR}/${BASE}.verify.dump"
ENC_TMP="${TMP_DIR}/${BASE}.dump.enc"
ENC="${BACKUP_DIR}/${BASE}.dump.enc"
SHA="${ENC}.sha256"
VERIFY_DB="${DB_NAME}_restore_verify_${STAMP}"
LOCK_FILE="${LEO_BACKUP_LOCK_FILE:-${BACKUP_DIR}/.backup.lock}"

SUCCESS=0
RESTORE_VERIFIED=0
OFFSITE_STATUS="not-configured"
OFFSITE_DETAIL=""
ROTATION_STATUS="not-run"
ROTATION_DETAIL=""
TOC_ENTRIES=0
SIZE_BYTES=0
SHA256=""
PREVIOUS_LAST_VALID="$(jq -r '.lastValidBackup // empty' "$STATUS_FILE" 2>/dev/null || true)"
LAST_VALID="$PREVIOUS_LAST_VALID"
FAILURE_MESSAGE=""

log() { printf '[backup] %s\n' "$*" >&2; }
fail() { FAILURE_MESSAGE="$*"; log "ERROR: $*"; exit 1; }

cleanup() {
    local rc=$?
    set +e
    dropdb --if-exists "$VERIFY_DB" >/dev/null 2>&1 || true
    rm -rf "$TMP_DIR"
    if [[ "$SUCCESS" -ne 1 ]]; then
        [[ -n "$FAILURE_MESSAGE" ]] || FAILURE_MESSAGE="backup cycle failed with exit code ${rc}"
        write_status "failure" "$FAILURE_MESSAGE"
        notify "failure" "$FAILURE_MESSAGE"
    fi
    exit "$rc"
}
trap cleanup EXIT

require_file() {
    [[ -r "$1" ]] || fail "required file is not readable: $1"
}

write_status() {
    local status="$1"
    local message="${2:-}"
    local completed_at
    completed_at="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    mkdir -p "$(dirname "$STATUS_FILE")" 2>/dev/null || true
    if command -v jq >/dev/null 2>&1; then
        jq -n \
            --arg status "$status" \
            --arg startedAtUtc "$STARTED_AT" \
            --arg completedAtUtc "$completed_at" \
            --arg tag "$TAG" \
            --arg database "$DB_NAME" \
            --arg backupFile "$LAST_VALID" \
            --arg sha256 "$SHA256" \
            --arg message "$message" \
            --arg offsiteStatus "$OFFSITE_STATUS" \
            --arg offsiteDetail "$OFFSITE_DETAIL" \
            --arg rotationStatus "$ROTATION_STATUS" \
            --arg rotationDetail "$ROTATION_DETAIL" \
            --argjson sizeBytes "$SIZE_BYTES" \
            --argjson tocEntries "$TOC_ENTRIES" \
            --argjson restoreVerified "$([[ "$RESTORE_VERIFIED" -eq 1 ]] && echo true || echo false)" \
            --argjson success "$([[ "$status" == "success" ]] && echo true || echo false)" \
            '{
                status: $status,
                success: $success,
                startedAtUtc: $startedAtUtc,
                completedAtUtc: $completedAtUtc,
                tag: $tag,
                database: $database,
                backupFile: (if $backupFile == "" then null else $backupFile end),
                sizeBytes: $sizeBytes,
                sha256: (if $sha256 == "" then null else $sha256 end),
                tocEntries: $tocEntries,
                restoreVerified: $restoreVerified,
                offsite: { status: $offsiteStatus, detail: $offsiteDetail },
                rotation: { status: $rotationStatus, detail: $rotationDetail },
                lastValidBackup: (if $backupFile == "" then null else $backupFile end),
                message: $message
            }' > "${STATUS_FILE}.tmp" 2>/dev/null \
            && mv "${STATUS_FILE}.tmp" "$STATUS_FILE" \
            && chmod 644 "$STATUS_FILE" 2>/dev/null || true
    else
        printf '{"status":"%s","message":"%s","completedAtUtc":"%s"}\n' \
            "$status" "$message" "$completed_at" > "$STATUS_FILE" 2>/dev/null || true
    fi
}

notify() {
    local status="$1"
    local message="$2"
    [[ -n "$WEBHOOK" ]] || return 0
    command -v curl >/dev/null 2>&1 || { log "webhook configured but curl is missing"; return 0; }
    local payload
    payload="$(jq -n \
        --arg status "$status" \
        --arg message "$message" \
        --arg host "$(hostname)" \
        --arg database "$DB_NAME" \
        --arg backupFile "$LAST_VALID" \
        --arg completedAtUtc "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
        '{event:"leoaccess.backup", status:$status, message:$message, host:$host, database:$database, backupFile:$backupFile, completedAtUtc:$completedAtUtc}')"
    curl -fsS --max-time 10 -H 'Content-Type: application/json' -d "$payload" "$WEBHOOK" \
        >/dev/null 2>&1 || log "webhook notification failed"
}

install -d -m 755 -o postgres -g postgres "$BACKUP_DIR" 2>/dev/null || mkdir -p "$BACKUP_DIR" 2>/dev/null || true
[[ -d "$BACKUP_DIR" ]] || fail "backup directory does not exist and could not be created: $BACKUP_DIR"
write_status "running" "backup cycle started"

[[ "$(id -un)" == "postgres" || "$EUID" -eq 0 ]] \
    || fail "run as postgres (or root) so peer authentication and ownership are correct"
require_file "$PASS_FILE"
command -v pg_dump >/dev/null 2>&1 || fail "pg_dump is required"
command -v pg_restore >/dev/null 2>&1 || fail "pg_restore is required"
command -v openssl >/dev/null 2>&1 || fail "openssl is required"
command -v psql >/dev/null 2>&1 || fail "psql is required"
command -v createdb >/dev/null 2>&1 || fail "createdb is required"
command -v dropdb >/dev/null 2>&1 || fail "dropdb is required"
command -v sha256sum >/dev/null 2>&1 || fail "sha256sum is required"
command -v flock >/dev/null 2>&1 || fail "flock is required"

umask 077

exec 9>"$LOCK_FILE"
flock -n 9 || fail "another backup cycle is already running"

log "dumping ${DB_NAME}"
pg_dump --format=custom --no-owner --no-privileges --file="$DUMP" "$DB_NAME"
pg_restore --list "$DUMP" > "${TMP_DIR}/toc.txt"
TOC_ENTRIES="$(wc -l < "${TMP_DIR}/toc.txt")"
[[ "$TOC_ENTRIES" -gt 0 ]] || fail "pg_restore listed no archive entries"

log "encrypting with AES-256-CBC/PBKDF2"
openssl enc -aes-256-cbc -pbkdf2 -salt -pass "file:${PASS_FILE}" \
    -in "$DUMP" -out "$ENC_TMP"
[[ -s "$ENC_TMP" ]] || fail "encrypted archive is empty"

log "checking encrypted archive"
openssl enc -d -aes-256-cbc -pbkdf2 -pass "file:${PASS_FILE}" \
    -in "$ENC_TMP" -out "$VERIFY_DUMP"
cmp -s "$DUMP" "$VERIFY_DUMP" || fail "decrypted archive differs from the source dump"
pg_restore --list "$VERIFY_DUMP" >/dev/null

log "restoring into temporary database ${VERIFY_DB}"
createdb "$VERIFY_DB"
pg_restore --no-owner --no-privileges --dbname="$VERIFY_DB" "$VERIFY_DUMP" >/dev/null

log "verifying restored core tables"
for table in users devices sessions audit_events enrolment_tokens; do
    live="$(psql -At -d "$DB_NAME" -c "select count(*) from ${table}" 2>/dev/null || echo 0)"
    restored="$(psql -At -d "$VERIFY_DB" -c "select count(*) from ${table}" 2>/dev/null || echo 0)"
    printf '  %-20s live=%-12s restored=%-12s\n' "$table" "$live" "$restored" >&2
    [[ "$restored" =~ ^[0-9]+$ ]] || fail "restored count for ${table} is not numeric"
    if [[ "$table" == "users" || "$table" == "devices" ]]; then
        [[ "$restored" -eq "$live" ]] || fail "restored ${table} count ${restored} != live ${live}"
    else
        [[ "$restored" -ge 1 ]] || fail "restored ${table} is empty"
    fi
done

RESTORE_VERIFIED=1
dropdb --if-exists "$VERIFY_DB" >/dev/null 2>&1 || true

log "promoting verified backup"
mv "$ENC_TMP" "$ENC"
SHA256="$(sha256sum "$ENC" | awk '{print $1}')"
printf '%s  %s\n' "$SHA256" "$(basename "$ENC")" > "$SHA"
chmod 640 "$ENC" "$SHA"
SIZE_BYTES="$(stat -c %s "$ENC")"
LAST_VALID="$ENC"

if [[ -n "$REMOTE" ]]; then
    command -v rclone >/dev/null 2>&1 \
        || fail "LEO_BACKUP_REMOTE is set but rclone is not installed"
    log "copying verified backup to ${REMOTE}"
    rclone copyto "$ENC" "${REMOTE%/}/$(basename "$ENC")" --checksum
    rclone copyto "$SHA" "${REMOTE%/}/$(basename "$SHA")" --checksum
    rclone check "$BACKUP_DIR" "$REMOTE" \
        --include "$(basename "$ENC")" \
        --include "$(basename "$SHA")" \
        --checksum >/dev/null
    OFFSITE_STATUS="verified"
    OFFSITE_DETAIL="${REMOTE%/}/$(basename "$ENC")"
else
    OFFSITE_STATUS="not-configured"
    OFFSITE_DETAIL="set LEO_BACKUP_REMOTE (rclone remote) or use the PC offsite pull task"
fi

if [[ -f "$ROTATE_SCRIPT" ]]; then
    log "applying retention after validation"
    if command -v python3 >/dev/null 2>&1; then
        ROTATION_DETAIL="$(python3 "$ROTATE_SCRIPT" \
            --dir "$BACKUP_DIR" \
            --db "$DB_NAME" \
            --last-valid "$ENC" \
            --daily-days "$DAILY_DAYS" \
            --weekly-days "$WEEKLY_DAYS" \
            --monthly-months "$MONTHLY_MONTHS" \
            --apply 2>&1)" || fail "retention rotation failed"
        ROTATION_STATUS="applied"
    else
        ROTATION_STATUS="skipped"
        ROTATION_DETAIL="python3 is not installed"
    fi
else
    ROTATION_STATUS="skipped"
    ROTATION_DETAIL="rotation script not found: ${ROTATE_SCRIPT}"
fi

SUCCESS=1
write_status "success" "verified backup completed"
notify "success" "verified backup completed: ${LAST_VALID}"
log "complete: ${LAST_VALID} (${SIZE_BYTES} bytes, sha256 ${SHA256})"
