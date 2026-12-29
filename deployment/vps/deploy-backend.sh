#!/usr/bin/env bash
set -euo pipefail

# Publishes LeoAccess.Backend, runs EF Core migrations, configures Nginx reverse proxy,
# and starts the systemd service.
#
# Usage: sudo ./deploy-backend.sh <backend-domain>
#
# The application is published to a staging tree, the service is stopped, migrations
# are applied, and the live tree is swapped atomically. App_Data (uploaded packages,
# release feed and storage history) is carried across the swap. A failed start or
# health probe restores the previous tree.
BACKEND_DOMAIN="${1:?Provide public backend domain name (e.g. rdp.your-domain.example)}"

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
SOLUTION_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
PUBLISH_ROOT="/opt/leoaccess"
PUBLISH_DIR="${PUBLISH_ROOT}/app"
ENV_DIR="/etc/leoaccess"
ENV_FILE="${ENV_DIR}/leoaccess.env"
RELEASE_ID="$(date -u +%Y%m%dT%H%M%S)-$$"
STAGING_DIR="${PUBLISH_ROOT}/app-staging-${RELEASE_ID}"
BACKUP_DIR="${PUBLISH_ROOT}/app-pre-${RELEASE_ID}"

cleanup_staging() {
  if [[ -d "${STAGING_DIR}" ]]; then
    rm -rf -- "${STAGING_DIR}"
  fi
}
trap cleanup_staging EXIT

mkdir -p "${ENV_DIR}" "${PUBLISH_ROOT}"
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

# Load REMOTEDESKTOP_DB for EF Core migration execution.
set -a
# shellcheck source=/dev/null
source "${ENV_FILE}"
set +a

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
# partially migrated schema. It is restarted if migration fails.
systemctl stop leoaccess-backend 2>/dev/null || true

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
  systemctl start leoaccess-backend 2>/dev/null || true
  exit 1
fi

# Carry the live runtime data across the swap. It is moved, not copied, so the
# multi-gigabyte package and release feed costs no extra disk or deploy time.
if [[ -d "${PUBLISH_DIR}/App_Data" ]]; then
  rm -rf -- "${STAGING_DIR}/App_Data"
  mv "${PUBLISH_DIR}/App_Data" "${STAGING_DIR}/App_Data"
elif [[ ! -d "${STAGING_DIR}/App_Data" ]]; then
  mkdir -p "${STAGING_DIR}/App_Data"
fi
chown -R leoaccess:leoaccess "${STAGING_DIR}"

restore_previous_tree() {
  systemctl stop leoaccess-backend 2>/dev/null || true
  if [[ -d "${BACKUP_DIR}" ]]; then
    # Recover App_Data from the new tree, including the case where the final
    # rename failed after App_Data had already been moved.
    if [[ -d "${STAGING_DIR}/App_Data" ]]; then
      rm -rf -- "${BACKUP_DIR}/App_Data"
      mv "${STAGING_DIR}/App_Data" "${BACKUP_DIR}/App_Data"
    fi
    if [[ -d "${PUBLISH_DIR}/App_Data" ]]; then
      rm -rf -- "${BACKUP_DIR}/App_Data"
      mv "${PUBLISH_DIR}/App_Data" "${BACKUP_DIR}/App_Data"
    fi
    rm -rf -- "${PUBLISH_DIR}"
    mv "${BACKUP_DIR}" "${PUBLISH_DIR}"
  fi
  systemctl start leoaccess-backend 2>/dev/null || true
}

if [[ -d "${PUBLISH_DIR}" ]]; then
  mv "${PUBLISH_DIR}" "${BACKUP_DIR}"
fi
if ! mv "${STAGING_DIR}" "${PUBLISH_DIR}"; then
  echo "ERROR: could not activate the staged application; restoring the previous tree." >&2
  restore_previous_tree
  exit 1
fi

cp "${SCRIPT_DIR}/leoaccess-backend.service.template" /etc/systemd/system/leoaccess-backend.service
systemctl daemon-reload
systemctl enable leoaccess-backend >/dev/null

LISTEN_URL="$(grep '^ASPNETCORE_URLS=' "${ENV_FILE}" | tail -n1 | cut -d= -f2- | cut -d';' -f1)"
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

if ! systemctl restart leoaccess-backend || ! health_ok; then
  echo "ERROR: the new backend did not become healthy; rolling back." >&2
  restore_previous_tree
  exit 1
fi

# Keep the three newest rollback trees; StorageStatusService also prunes these
# after the 30-minute deployment grace period.
mapfile -t old_backups < <(
  find "${PUBLISH_ROOT}" -mindepth 1 -maxdepth 1 -type d -name 'app-pre-*' \
    -printf '%T@ %p\n' | sort -nr | tail -n +4 | cut -d' ' -f2-
)
for old_backup in "${old_backups[@]}"; do
  [[ -n "${old_backup}" ]] && rm -rf -- "${old_backup}"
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
echo "Previous application tree kept at ${BACKUP_DIR} until the next deploys prune it."
echo "Stage Windows installers into ${PUBLISH_DIR}/App_Data/HostInstaller and ${PUBLISH_DIR}/App_Data/ControllerPackage (owned by leoaccess:leoaccess) so /invite/{token} and /download/controller serve remotely."
