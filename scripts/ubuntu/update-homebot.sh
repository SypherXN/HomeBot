#!/usr/bin/env bash
# Pull latest code, republish, and restart HomeBot (Ubuntu + systemd).
# Run as root: sudo bash /opt/homebot/app/scripts/ubuntu/update-homebot.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=_common.sh
source "${SCRIPT_DIR}/_common.sh"

INSTALL_ROOT="${HOMEBOT_INSTALL_ROOT:-/opt/homebot}"
APP_DIR="${HOMEBOT_APP_DIR:-${HOMEBOT_INSTALL_DIR:-${INSTALL_ROOT}/app}}"
SERVICE_NAME="${HOMEBOT_SERVICE_NAME:-homebot.service}"
ENV_FILE="${APP_DIR}/.env"

if [[ "$(id -u)" -ne 0 ]]; then
  echo "Run as root: sudo bash $0" >&2
  exit 1
fi

if [[ ! -d "${APP_DIR}/.git" ]]; then
  echo "No git repo at ${APP_DIR}" >&2
  echo "Install first: sudo bash scripts/ubuntu/install-homebot.sh https://github.com/YOUR_USER/HomeBot.git" >&2
  exit 1
fi

if [[ ! -f "${ENV_FILE}" ]]; then
  echo "Missing ${ENV_FILE} — run install-homebot.sh or copy .env.example to .env" >&2
  exit 1
fi

if ! env_file_ready "${ENV_FILE}"; then
  echo "==> ${ENV_FILE} is incomplete; fix secrets before updating the running service." >&2
  print_env_reminder "${ENV_FILE}" "${SERVICE_NAME}"
  exit 1
fi

BK_DIR="${HOMEBOT_BACKUP_DIR:-$(read_env_var "${ENV_FILE}" HOMEBOT_BACKUP_DIR || true)}"
BK_DIR="${BK_DIR:-${INSTALL_ROOT}/backups}"

# Resolve the SQLite file from HOMEBOT_DATABASE_PATH (bare path or "Data Source=..." form).
DB_PATH="$(read_env_var "${ENV_FILE}" HOMEBOT_DATABASE_PATH || true)"
DB_PATH="${DB_PATH:-${APP_DIR}/homebot.db}"
if [[ "${DB_PATH,,}" == "data source="* ]]; then
  DB_PATH="${DB_PATH:12}"
  DB_PATH="${DB_PATH%%;*}"
fi
[[ "${DB_PATH}" == /* ]] || DB_PATH="${APP_DIR}/${DB_PATH}"

KEEP_DAYS="${HOMEBOT_BACKUP_KEEP_DAYS:-14}"
HEALTH_URL="${HOMEBOT_HEALTH_URL:-http://127.0.0.1:5050/api/health}"

snapshot_db() {
  local base stamp
  if [[ ! -f "${DB_PATH}" ]]; then
    echo "==> No database at ${DB_PATH}; skipping pre-update snapshot."
    return 0
  fi
  mkdir -p "${BK_DIR}"
  base="$(basename "${DB_PATH}")"
  stamp="$(date +%F-%H%M)"
  cp -a "${DB_PATH}" "${BK_DIR}/${base}.${stamp}"
  # cp -a keeps the live DB mtime; mark the snapshot time instead (same as backup-homebot-sqlite.sh).
  touch "${BK_DIR}/${base}.${stamp}"
  for ext in wal shm; do
    if [[ -f "${DB_PATH}-${ext}" ]]; then
      cp -a "${DB_PATH}-${ext}" "${BK_DIR}/${base}.${stamp}-${ext}"
      touch "${BK_DIR}/${base}.${stamp}-${ext}"
    fi
  done
  echo "==> Pre-update database snapshot: ${BK_DIR}/${base}.${stamp}"
  if [[ "${KEEP_DAYS}" =~ ^[0-9]+$ ]] && [[ "${KEEP_DAYS}" -gt 0 ]]; then
    find "${BK_DIR}" -maxdepth 1 -type f -name "${base}.*" -mtime "+${KEEP_DAYS}" -delete
  fi
}

wait_for_health() {
  local attempt
  if ! command -v curl >/dev/null 2>&1; then
    echo "==> curl not installed; skipping ${HEALTH_URL} check." >&2
    return 0
  fi
  echo "==> Waiting for ${HEALTH_URL}..."
  for attempt in $(seq 1 15); do
    if curl -fsS --max-time 2 "${HEALTH_URL}" >/dev/null 2>&1; then
      echo "==> Health check passed."
      return 0
    fi
    sleep 1
  done
  echo "ERROR: ${SERVICE_NAME} did not pass ${HEALTH_URL} within 15s." >&2
  journalctl -u "${SERVICE_NAME}" -n 30 --no-pager >&2 || true
  return 1
}

stopped=0
on_exit() {
  local status
  status=$?
  if [[ "${stopped}" -eq 1 ]] && ! systemctl is-active --quiet "${SERVICE_NAME}"; then
    echo "Update failed (exit ${status}); restarting ${SERVICE_NAME} (check the publish output if publish failed)..." >&2
    systemctl start "${SERVICE_NAME}" || echo "ERROR: could not restart ${SERVICE_NAME}; start it manually." >&2
  fi
  exit "$status"
}
trap on_exit EXIT

# Pull and build into publish.new while the live service keeps running; only stop for snapshot + atomic swap.
echo "==> git pull (${APP_DIR})"
sudo -u homebot bash -c "cd '${APP_DIR}' && git pull --ff-only"

echo "==> script permissions"
ensure_script_executables "${APP_DIR}"

echo "==> dotnet publish (staging)"
stage_homebot "${APP_DIR}"

if systemctl is-active --quiet "${SERVICE_NAME}" 2>/dev/null; then
  echo "==> Stopping ${SERVICE_NAME}..."
  systemctl stop "${SERVICE_NAME}"
  stopped=1
fi

snapshot_db

echo "==> Activating staged publish"
activate_staged_homebot "${APP_DIR}"

echo "==> Starting ${SERVICE_NAME}..."
systemctl start "${SERVICE_NAME}"
stopped=0
wait_for_health
systemctl --no-pager status "${SERVICE_NAME}" || true

echo ""
echo "Done."
