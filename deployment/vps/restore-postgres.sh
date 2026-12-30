#!/usr/bin/env bash
set -euo pipefail

# Stage 2E: Safe PostgreSQL restore script for LeoAccess Backend.
# Usage:
#   sudo bash deployment/vps/restore-postgres.sh /var/backups/leoaccess/leoaccess_prod-YYYYMMDDTHHMMSSZ.dump [--force]
# Refuses to drop or overwrite the database unless --force is explicitly passed.

if [[ $# -lt 1 ]]; then
  echo "Usage: $0 <backup_file.dump> [--force]" >&2
  exit 2
fi

BACKUP_FILE="$1"
FORCE_RESTORE="${2:-}"
ENV_FILE="${REMOTEDESKTOP_ENV_FILE:-/etc/leoaccess/leoaccess.env}"

if [[ ! -f "$BACKUP_FILE" ]]; then
  echo "ERROR: Backup file not found: $BACKUP_FILE" >&2
  exit 1
fi

if [[ -f "${BACKUP_FILE}.sha256" ]]; then
  echo "Verifying SHA-256 checksum for '$BACKUP_FILE'..."
  sha256sum -c "${BACKUP_FILE}.sha256"
fi

if [[ "$FORCE_RESTORE" != "--force" ]]; then
  echo "ABORTED: Refusing destructive restore without '--force'. Stop leoaccess-backend first and pass '--force' explicitly." >&2
  exit 2
fi

if [[ -f "$ENV_FILE" ]]; then
  # Parse KEY=VALUE lines without executing the environment file as shell code.
  while IFS='=' read -r key value || [[ -n "$key" ]]; do
    [[ "$key" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || continue
    value="${value%$'\r'}"
    if [[ "$value" == \"*\" || "$value" == \'*\' ]]; then
      value="${value:1:${#value}-2}"
    fi
    export "$key=$value"
  done < "$ENV_FILE"
fi

DB_NAME="${PGDATABASE:-leoaccess_prod}"
DB_USER="${PGUSER:-leoaccess_app}"
DB_HOST="${PGHOST:-127.0.0.1}"
DB_PORT="${PGPORT:-5432}"

if [[ -n "${REMOTEDESKTOP_DB:-}" && -z "${PGPASSWORD:-}" ]]; then
  for kv in ${REMOTEDESKTOP_DB//;/ }; do
    key="${kv%%=*}"
    val="${kv#*=}"
    case "${key,,}" in
      host|server) DB_HOST="$val" ;;
      port) DB_PORT="$val" ;;
      database|initial\ catalog) DB_NAME="$val" ;;
      username|user\ id|uid) DB_USER="$val" ;;
      password|pwd) export PGPASSWORD="$val" ;;
    esac
  done
fi

command -v pg_restore >/dev/null 2>&1 || {
  echo "ERROR: pg_restore is not installed or not on PATH." >&2
  exit 1
}

echo "Restoring '$BACKUP_FILE' into database '$DB_NAME' on $DB_HOST:$DB_PORT..."
pg_restore \
  --clean \
  --if-exists \
  --no-owner \
  --no-privileges \
  --single-transaction \
  --host="$DB_HOST" \
  --port="$DB_PORT" \
  --username="$DB_USER" \
  --dbname="$DB_NAME" \
  "$BACKUP_FILE"

echo "PostgreSQL restore complete. Start leoaccess-backend and inspect /api/health."
