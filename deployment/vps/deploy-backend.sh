#!/usr/bin/env bash
set -euo pipefail

# Publishes LeoAccess.Backend, runs EF Core migrations, configures Nginx reverse proxy, and starts systemd service.
# Usage: sudo ./deploy-backend.sh <backend-domain>
BACKEND_DOMAIN="${1:?Provide public backend domain name (e.g. rdp.your-domain.example)}"

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
SOLUTION_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
PUBLISH_DIR="/opt/leoaccess/app"
ENV_DIR="/etc/leoaccess"
ENV_FILE="${ENV_DIR}/leoaccess.env"

mkdir -p "${ENV_DIR}" "${PUBLISH_DIR}"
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

# Load REMOTEDESKTOP_DB for EF Core migration execution
set -a
# shellcheck source=/dev/null
source "${ENV_FILE}"
set +a

dotnet publish "${SOLUTION_ROOT}/src/LeoAccess.Backend/LeoAccess.Backend.csproj" \
  -c Release \
  -o "${PUBLISH_DIR}"

export PATH="${PATH}:/root/.dotnet/tools"
if ! command -v dotnet-ef >/dev/null 2>&1; then
  dotnet tool install --global dotnet-ef --version 10.0.0 || dotnet tool install --global dotnet-ef
fi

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

dotnet ef database update \
  --project "${SOLUTION_ROOT}/src/LeoAccess.Infrastructure/LeoAccess.Infrastructure.csproj" \
  --startup-project "${SOLUTION_ROOT}/src/LeoAccess.Backend/LeoAccess.Backend.csproj"

chown -R leoaccess:leoaccess "${PUBLISH_DIR}"

cp "${SCRIPT_DIR}/leoaccess-backend.service.template" /etc/systemd/system/leoaccess-backend.service
systemctl daemon-reload
systemctl enable leoaccess-backend
systemctl restart leoaccess-backend

sed -e "s|{{BACKEND_DOMAIN}}|${BACKEND_DOMAIN}|g" \
  "${SCRIPT_DIR}/nginx-leoaccess.conf.template" > /etc/nginx/sites-available/leoaccess
ln -sf /etc/nginx/sites-available/leoaccess /etc/nginx/sites-enabled/leoaccess
nginx -t
systemctl reload nginx

# Install the narrowly scoped OS-cache cleanup helper used by the Controller's
# Server Storage dashboard (journald, apt, package caches and disabled snaps).
if [[ -x "${SCRIPT_DIR}/install-system-clean.sh" || -f "${SCRIPT_DIR}/install-system-clean.sh" ]]; then
  bash "${SCRIPT_DIR}/install-system-clean.sh"
fi

echo "LeoAccess.Backend published, migrated, and running behind Nginx for https://${BACKEND_DOMAIN}."
echo "Stage Windows installers into ${PUBLISH_DIR}/App_Data/HostInstaller and ${PUBLISH_DIR}/App_Data/ControllerPackage (owned by leoaccess:leoaccess) so /invite/{token} and /download/controller serve remotely."
echo "If TLS is not yet configured on Nginx, run: sudo certbot --nginx -d ${BACKEND_DOMAIN}"
