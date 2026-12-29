#!/usr/bin/env bash
set -euo pipefail

# Publishes LeoAccess.Backend, runs EF Core migrations, configures Nginx reverse proxy,
# and starts the systemd service.
#
# Usage: sudo ./deploy-backend.sh <backend-domain>
#
# Persistent runtime data (installers, release feed, storage history, signing keys) lives
# outside the replaceable application tree at /var/lib/leoaccess/App_Data and is exposed
# to the app through a symlink. The EXIT trap may delete only the staging binaries, never
# the persistent data. A failed or interrupted deploy restores the previous application
# tree; migrations are applied before the swap and must remain backward-compatible because
# the database is not rolled back.
BACKEND_DOMAIN="${1:?Provide public backend domain name (e.g. rdp.your-domain.example)}"

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
SOLUTION_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
PUBLISH_ROOT="/opt/leoaccess"
PUBLISH_DIR="${PUBLISH_ROOT}/app"
DATA_ROOT="/var/lib/leoaccess"
APP_DATA_DIR="${DATA_ROOT}/App_Data"
ENV_DIR="/etc/leoaccess"
ENV_FILE="${ENV_DIR}/leoaccess.env"
SERVICE_NAME="leoaccess-backend"
RELEASE_ID="$(date -u +%Y%m%dT%H%M%S)-$$"
STAGING_DIR="${PUBLISH_ROOT}/app-staging-${RELEASE_ID}"
BACKUP_DIR="${PUBLISH_ROOT}/app-pre-${RELEASE_ID}"
LEGACY_DATA_BACKUP=""
DEPLOY_COMPLETE=0
LIVE_ACTIVATED=0
SERVICE_STOPPED=0

# Reads a KEY=VALUE line without executing the file as shell code. The last matching
# line wins, surrounding whitespace and matching single/double quotes are stripped, and
# no variable expansion or command substitution is performed.
read_env_value() {
  local key="$1"
  awk -v key="$key" '
    { sub(/\r$/, "") }
    /^[[:space:]]*#/ { next }
    {
      line = $0
      sub(/^[[:space:]]*export[[:space:]]+/, "", line)
      eq = index(line, "=")
      if (eq == 0) next
      name = substr(line, 1, eq - 1)
      gsub(/[[:space:]]/, "", name)
      if (name != key) next
      value = substr(line, eq + 1)
      sub(/^[[:space:]]+/, "", value)
      sub(/[[:space:]]+$/, "", value)
    }
    END { print value }
  ' "$ENV_FILE"
}

strip_matching_quotes() {
  local value="$1"
  if [[ ${#value} -ge 2 ]]; then
    if [[ "${value:0:1}" == '"' && "${value: -1}" == '"' ]]; then
      value="${value:1:${#value}-2}"
    elif [[ "${value:0:1}" == "'" && "${value: -1}" == "'" ]]; then
      value="${value:1:${#value}-2}"
    fi
  fi
  printf '%s' "$value"
}

env_value() {
  local raw
  raw="$(read_env_value "$1")"
  strip_matching_quotes "$raw"
}

# Export the same KEY=VALUE pairs a shell `source` would have provided, but
# without evaluating the file. Invalid names or non-assignment lines are ignored.
export_env_values() {
  local line name value
  while IFS= read -r line || [[ -n "${line}" ]]; do
    line="${line%$'\r'}"
    line="${line#"${line%%[![:space:]]*}"}"
    [[ -z "${line}" || "${line:0:1}" == "#" ]] && continue
    if [[ "${line}" == export[[:space:]]* ]]; then
      line="${line#export}"
      line="${line#"${line%%[![:space:]]*}"}"
    fi
    if [[ "${line}" =~ ^([A-Za-z_][A-Za-z0-9_]*)=(.*)$ ]]; then
      name="${BASH_REMATCH[1]}"
      value="$(strip_matching_quotes "${BASH_REMATCH[2]}")"
      export "${name}=${value}"
    fi
  done < "${ENV_FILE}"
}

restore_previous_tree() {
  systemctl stop "${SERVICE_NAME}" 2>/dev/null || true
  if [[ -d "${BACKUP_DIR}" ]]; then
    # App_Data is a symlink to persistent storage, so removing the live tree here
    # never touches live data.
    rm -rf -- "${PUBLISH_DIR}"
    mv "${BACKUP_DIR}" "${PUBLISH_DIR}"
    LIVE_ACTIVATED=0
  fi
  if [[ -d "${PUBLISH_DIR}" && ! -e "${PUBLISH_DIR}/App_Data" && ! -L "${PUBLISH_DIR}/App_Data" ]]; then
    ln -s "${APP_DATA_DIR}" "${PUBLISH_DIR}/App_Data"
  fi
  systemctl start "${SERVICE_NAME}" 2>/dev/null || true
  SERVICE_STOPPED=0
}

cleanup_on_exit() {
  local status=$?
  trap '' EXIT INT TERM HUP
  set +e

  if [[ "${DEPLOY_COMPLETE}" != "1" ]]; then
    if [[ "${LIVE_ACTIVATED}" == "1" && -d "${BACKUP_DIR}" ]]; then
      echo "Deploy interrupted or failed; restoring the previous application tree." >&2
      restore_previous_tree
    elif [[ ! -e "${PUBLISH_DIR}" && -d "${BACKUP_DIR}" ]]; then
      mv "${BACKUP_DIR}" "${PUBLISH_DIR}"
      if [[ ! -e "${PUBLISH_DIR}/App_Data" && ! -L "${PUBLISH_DIR}/App_Data" ]]; then
        ln -s "${APP_DATA_DIR}" "${PUBLISH_DIR}/App_Data"
      fi
      systemctl start "${SERVICE_NAME}" 2>/dev/null || true
    elif [[ "${SERVICE_STOPPED}" == "1" && -d "${PUBLISH_DIR}" ]]; then
      systemctl start "${SERVICE_NAME}" 2>/dev/null || true
    fi
  fi

  # Cleanup may remove only the staging binaries. App_Data is a symlink whose target
  # lives under /var/lib/leoaccess and is never part of the staging tree.
  if [[ -n "${STAGING_DIR}" && -d "${STAGING_DIR}" && "${STAGING_DIR}" != "${PUBLISH_DIR}" ]]; then
    rm -rf -- "${STAGING_DIR}"
  fi
  if [[ -n "${LEGACY_DATA_BACKUP}" && -d "${LEGACY_DATA_BACKUP}" ]]; then
    # Keep the one-time legacy copy for operator recovery; it is never the live copy.
    echo "Legacy App_Data copy retained at ${LEGACY_DATA_BACKUP}." >&2
  fi

  exit "${status}"
}
trap cleanup_on_exit EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP

mkdir -p "${ENV_DIR}" "${PUBLISH_ROOT}" "${DATA_ROOT}"
chown root:leoaccess "${ENV_DIR}"
chmod 750 "${ENV_DIR}"
if [[ ! -f "${ENV_FILE}" && -f "${ENV_DIR}/server.env" ]]; then
  mv "${ENV_DIR}/server.env" "${ENV_FILE}"
  echo "Migrated legacy environment file server.env -> leoaccess.env."
fi
touch "${ENV_FILE}"
chown root:root "${ENV_FILE}"
chmod 600 "${ENV_FILE}"

if ! grep -q '^SESSION_SECRET=' "${ENV_FILE}"; then
  echo "SESSION_SECRET=$(openssl rand -hex 48)" >> "${ENV_FILE}"
fi
if ! grep -q '^ASPNETCORE_ENVIRONMENT=' "${ENV_FILE}"; then
  echo "ASPNETCORE_ENVIRONMENT=Production" >> "${ENV_FILE}"
fi
if ! grep -q '^ASPNETCORE_URLS=' "${ENV_FILE}"; then
  echo "ASPNETCORE_URLS=http://127.0.0.1:55181" >> "${ENV_FILE}"
fi
if ! grep -q '^Relay__PublicBaseUrl=' "${ENV_FILE}"; then
  echo "Relay__PublicBaseUrl=https://${BACKEND_DOMAIN}" >> "${ENV_FILE}"
fi

# Parse only the values the deploy needs, and export harmless KEY=VALUE pairs for
# dotnet-ef configuration. Never source the environment file: passwords may contain
# $, ;, spaces or other shell metacharacters.
export_env_values
REMOTEDESKTOP_DB="$(env_value REMOTEDESKTOP_DB)"
if [[ -z "${REMOTEDESKTOP_DB}" ]]; then
  echo "ERROR: REMOTEDESKTOP_DB is missing from ${ENV_FILE}." >&2
  exit 1
fi
export REMOTEDESKTOP_DB
ASPNETCORE_ENVIRONMENT="$(env_value ASPNETCORE_ENVIRONMENT)"
[[ -n "${ASPNETCORE_ENVIRONMENT}" ]] && export ASPNETCORE_ENVIRONMENT

# Persistent data is created before any application tree is touched.
mkdir -p "${APP_DATA_DIR}"
chown leoaccess:leoaccess "${DATA_ROOT}" "${APP_DATA_DIR}"
chmod 750 "${DATA_ROOT}" "${APP_DATA_DIR}"

# One-time migration from the old in-tree App_Data. Copy to a temporary directory on
# the persistent filesystem, verify file count and byte count, then keep the old tree
# as a recoverable backup before creating the symlink.
migrate_legacy_app_data() {
  local live="${PUBLISH_DIR}/App_Data"
  [[ -e "${live}" || -L "${live}" ]] || return 0

  if [[ -L "${live}" ]]; then
    local current_target
    current_target="$(readlink -f "${live}" 2>/dev/null || true)"
    if [[ "${current_target}" != "$(readlink -f "${APP_DATA_DIR}")" ]]; then
      echo "ERROR: ${live} points to '${current_target}', expected '${APP_DATA_DIR}'." >&2
      return 1
    fi
    return 0
  fi
  [[ -d "${live}" ]] || return 0

  local migration_dir="${APP_DATA_DIR}.migrate-${RELEASE_ID}"
  rm -rf -- "${migration_dir}"
  mkdir -p "${migration_dir}"
  cp -a "${live}/." "${migration_dir}/"

  local source_files target_files source_bytes target_bytes
  source_files="$(find "${live}" -type f | wc -l)"
  target_files="$(find "${migration_dir}" -type f | wc -l)"
  source_bytes="$(find "${live}" -type f -printf '%s\n' | awk '{s+=$1} END {print s+0}')"
  target_bytes="$(find "${migration_dir}" -type f -printf '%s\n' | awk '{s+=$1} END {print s+0}')"
  if [[ "${source_files}" != "${target_files}" || "${source_bytes}" != "${target_bytes}" ]]; then
    echo "ERROR: legacy App_Data copy verification failed (files ${source_files}/${target_files}, bytes ${source_bytes}/${target_bytes})." >&2
    return 1
  fi

  if [[ -z "$(ls -A "${APP_DATA_DIR}")" ]]; then
    rmdir "${APP_DATA_DIR}"
    mv "${migration_dir}" "${APP_DATA_DIR}"
  else
    cp -a "${migration_dir}/." "${APP_DATA_DIR}/"
    rm -rf -- "${migration_dir}"
  fi
  chown -R leoaccess:leoaccess "${APP_DATA_DIR}"

  LEGACY_DATA_BACKUP="${DATA_ROOT}/legacy-App_Data-${RELEASE_ID}"
  mv "${live}" "${LEGACY_DATA_BACKUP}"
  ln -s "${APP_DATA_DIR}" "${live}"
  echo "Migrated App_Data to ${APP_DATA_DIR}; previous copy retained at ${LEGACY_DATA_BACKUP}."
}

# Publish beside the live tree first, so a failed build never leaves a half-written
# application behind the running service.
rm -rf -- "${STAGING_DIR}"
dotnet publish "${SOLUTION_ROOT}/src/LeoAccess.Backend/LeoAccess.Backend.csproj" \
  -c Release \
  -o "${STAGING_DIR}"
if [[ ! -f "${STAGING_DIR}/LeoAccess.Backend.dll" ]]; then
  echo "ERROR: publish output is missing LeoAccess.Backend.dll." >&2
  exit 1
fi

export PATH="${PATH}:/root/.dotnet/tools"
if ! command -v dotnet-ef >/dev/null 2>&1; then
  dotnet tool install --global dotnet-ef --version 10.0.0 || dotnet tool install --global dotnet-ef
fi

# Stop the old process before migrations so it never serves requests against a
# partially migrated schema.
systemctl stop "${SERVICE_NAME}" 2>/dev/null || true
SERVICE_STOPPED=1

migrate_legacy_app_data

# Always take a pre-migration backup when the database is local. Never block a deploy
# because pg_dump is unavailable, but make the failure visible.
if command -v pg_dump >/dev/null 2>&1; then
  mkdir -p /var/backups/leoaccess
  backup_file="/var/backups/leoaccess/leoaccess_prod-pre-migrate-$(date -u +%Y%m%dT%H%M%SZ).dump"
  if su - postgres -c "pg_dump -Fc leoaccess_prod" > "${backup_file}" 2>/tmp/leoaccess-predeploy-backup.err; then
    chmod 600 "${backup_file}"
    echo "Pre-migration backup: ${backup_file}"
  else
    echo "WARNING: pre-migration backup failed; see /tmp/leoaccess-predeploy-backup.err" >&2
  fi
fi

if ! dotnet ef database update \
  --project "${SOLUTION_ROOT}/src/LeoAccess.Infrastructure/LeoAccess.Infrastructure.csproj" \
  --startup-project "${SOLUTION_ROOT}/src/LeoAccess.Backend/LeoAccess.Backend.csproj"; then
  echo "ERROR: migration failed; restarting the previous backend." >&2
  systemctl start "${SERVICE_NAME}" 2>/dev/null || true
  SERVICE_STOPPED=0
  exit 1
fi

# The staged application gets a fresh symlink to persistent data. Publish output may
# contain a source-tree App_Data directory; it is discarded from staging only.
rm -rf -- "${STAGING_DIR}/App_Data"
ln -s "${APP_DATA_DIR}" "${STAGING_DIR}/App_Data"
chown -R -h leoaccess:leoaccess "${STAGING_DIR}"
if [[ ! -L "${STAGING_DIR}/App_Data" ]] \
  || [[ "$(readlink -f "${STAGING_DIR}/App_Data")" != "$(readlink -f "${APP_DATA_DIR}")" ]]; then
  echo "ERROR: staged App_Data symlink is invalid." >&2
  exit 1
fi

if [[ -d "${PUBLISH_DIR}" ]]; then
  mv "${PUBLISH_DIR}" "${BACKUP_DIR}"
  # Keep rollback trees free of the App_Data symlink so Storage cleanup can
  # never traverse into persistent data. The symlink is recreated on rollback.
  if [[ -L "${BACKUP_DIR}/App_Data" ]]; then
    rm -f -- "${BACKUP_DIR}/App_Data"
  fi
fi
if ! mv "${STAGING_DIR}" "${PUBLISH_DIR}"; then
  echo "ERROR: could not activate the staged application; restoring the previous tree." >&2
  restore_previous_tree
  exit 1
fi
LIVE_ACTIVATED=1

cp "${SCRIPT_DIR}/leoaccess-backend.service.template" /etc/systemd/system/leoaccess-backend.service
systemctl daemon-reload
systemctl enable "${SERVICE_NAME}" >/dev/null

LISTEN_URL="$(env_value ASPNETCORE_URLS)"
LISTEN_URL="${LISTEN_URL%%;*}"
LISTEN_URL="${LISTEN_URL:-http://127.0.0.1:55181}"
LISTEN_URL="${LISTEN_URL//0.0.0.0/127.0.0.1}"
HEALTH_URL="${LISTEN_URL%/}/api/health"

health_ok() {
  local body
  for _ in {1..20}; do
    body="$(curl -fsS --max-time 3 "${HEALTH_URL}" 2>/dev/null || true)"
    if [[ "${body}" == *'"databaseReady":true'* ]]; then
      return 0
    fi
    sleep 2
  done
  return 1
}

if ! systemctl restart "${SERVICE_NAME}" || ! health_ok; then
  echo "ERROR: the new backend did not become healthy; rolling back." >&2
  restore_previous_tree
  exit 1
fi
SERVICE_STOPPED=0
DEPLOY_COMPLETE=1

# Keep the three newest rollback trees; StorageStatusService also prunes these
# after the 30-minute deployment grace period.
mapfile -t old_backups < <(
  find "${PUBLISH_ROOT}" -mindepth 1 -maxdepth 1 -type d -name 'app-pre-*' \
    -printf '%T@ %p\n' | sort -nr | tail -n +4 | cut -d' ' -f2-
)
for old_backup in "${old_backups[@]}"; do
  [[ -n "${old_backup}" ]] && rm -rf -- "${old_backup}"
done

# Keep the legacy App_Data copy until the next successful deploy, then remove the oldest
# extra copies (never the live directory).
mapfile -t old_legacy < <(
  find "${DATA_ROOT}" -mindepth 1 -maxdepth 1 -type d -name 'legacy-App_Data-*' \
    -printf '%T@ %p\n' | sort -nr | tail -n +3 | cut -d' ' -f2-
)
for old_copy in "${old_legacy[@]}"; do
  [[ -n "${old_copy}" ]] && rm -rf -- "${old_copy}"
done

NGINX_SITE="/etc/nginx/sites-available/leoaccess"

install_nginx_site() {
  sed -e "s|{{BACKEND_DOMAIN}}|${BACKEND_DOMAIN}|g" \
    "${SCRIPT_DIR}/nginx-leoaccess.conf.template" > "${NGINX_SITE}.tmp"
  mv "${NGINX_SITE}.tmp" "${NGINX_SITE}"
  ln -sf "${NGINX_SITE}" /etc/nginx/sites-enabled/leoaccess
  nginx -t
  systemctl reload nginx
}

if [[ "${LEOACCESS_FORCE_NGINX:-0}" == "1" ]]; then
  install_nginx_site
  echo "Nginx site overwritten because LEOACCESS_FORCE_NGINX=1."
elif [[ ! -f "${NGINX_SITE}" ]] || ! grep -Eq 'listen[[:space:]]+(\[::\]:)?443' "${NGINX_SITE}"; then
  install_nginx_site
  echo "Installed the HTTP Nginx site; run certbot --nginx -d ${BACKEND_DOMAIN} to add HTTPS."
else
  # Certbot rewrites this file to add the TLS server block. Replacing it with the
  # HTTP-only template on every deploy silently removed HTTPS in the past.
  ln -sf "${NGINX_SITE}" /etc/nginx/sites-enabled/leoaccess
  nginx -t
  systemctl reload nginx
  echo "Preserved the existing HTTPS Nginx site (certbot-managed). Set LEOACCESS_FORCE_NGINX=1 to overwrite it."
fi

# Install the narrowly scoped OS-cache cleanup helper used by the Controller's
# Server Storage dashboard (journald, apt, package caches and disabled snaps).
if [[ -x "${SCRIPT_DIR}/install-system-clean.sh" || -f "${SCRIPT_DIR}/install-system-clean.sh" ]]; then
  bash "${SCRIPT_DIR}/install-system-clean.sh"
fi

echo "LeoAccess.Backend published, migrated, and running behind Nginx for https://${BACKEND_DOMAIN}."
echo "Persistent runtime data: ${APP_DATA_DIR} (linked from ${PUBLISH_DIR}/App_Data)."
echo "Previous application tree kept at ${BACKUP_DIR} until the next deploys prune it."
echo "Stage Windows installers into ${APP_DATA_DIR}/HostInstaller and ${APP_DATA_DIR}/ControllerPackage (owned by leoaccess:leoaccess) so /invite/{token} and /download/controller serve remotely."
