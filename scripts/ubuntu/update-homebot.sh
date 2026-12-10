#!/usr/bin/env bash
# Pull latest code, republish, and restart HomeBot (Ubuntu + systemd).
# Run as root: sudo bash /opt/homebot/app/scripts/ubuntu/update-homebot.sh
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

INSTALL_ROOT="${HOMEBOT_INSTALL_ROOT:-/opt/homebot}"
APP_DIR="${HOMEBOT_APP_DIR:-${HOMEBOT_INSTALL_DIR:-${INSTALL_ROOT}/app}}"
SERVICE_NAME="${HOMEBOT_SERVICE_NAME:-homebot.service}"

if [[ "$(id -u)" -ne 0 ]]; then
  echo "Run as root: sudo bash $0" >&2
  exit 1
fi

if [[ ! -d "${APP_DIR}/.git" ]]; then
  echo "No git repo at ${APP_DIR}" >&2
  echo "Install first: sudo bash scripts/ubuntu/install-homebot.sh https://github.com/YOUR_USER/HomeBot.git" >&2
  exit 1
fi

APP_DIR="$(cd -- "${APP_DIR}" && pwd -P)"
ENV_FILE="${APP_DIR}/.env"
LIVE_DIR="${APP_DIR}/publish"
PREVIOUS_DIR="${APP_DIR}/publish.old"

# Readiness cannot be verified without curl, and the updater must not mutate the
# deployment if it cannot check the result.
if ! command -v curl >/dev/null 2>&1; then
  echo "ERROR: curl is required to verify ${SERVICE_NAME} readiness; install it before updating." >&2
  exit 1
fi

# Serialize updates with util-linux flock. The lock lasts until all copies of fd 9
# close; a persistent dotnet publish build server can keep it held after exit.
if ! command -v flock >/dev/null 2>&1; then
  echo "ERROR: flock is required to prevent concurrent updates; install util-linux." >&2
  exit 1
fi
LOCK_FILE="${APP_DIR}/.update-homebot.lock"
# HOMEBOT_UPDATER_REEXEC is internal: never set it manually. It skips the second
# pull and requires the already-locked file description inherited across exec.
if [[ "${HOMEBOT_UPDATER_REEXEC:-}" == 1 ]]; then
  if [[ ! /dev/fd/9 -ef "${LOCK_FILE}" ]] || ! flock -n 9; then
    echo "ERROR: lost update lock across re-exec (${LOCK_FILE}); aborting." >&2
    exit 1
  fi
else
  exec 9<>"${LOCK_FILE}" || { echo "ERROR: cannot open update lock ${LOCK_FILE}." >&2; exit 1; }
  if ! flock -n 9; then
    echo "ERROR: another update is already running (lock ${LOCK_FILE})." >&2
    exit 1
  fi
fi

# shellcheck source=_common.sh
source "${SCRIPT_DIR}/_common.sh"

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
[[ "${BK_DIR}" == /* ]] || BK_DIR="${PWD}/${BK_DIR}"

# Resolve the SQLite file from HOMEBOT_DATABASE_PATH (bare path or "Data Source=..." form).
DB_PATH="$(read_env_var "${ENV_FILE}" HOMEBOT_DATABASE_PATH || true)"
DB_PATH="${DB_PATH:-${APP_DIR}/homebot.db}"
if [[ "${DB_PATH,,}" == "data source="* ]]; then
  DB_PATH="${DB_PATH:12}"
  DB_PATH="${DB_PATH%%;*}"
fi
[[ "${DB_PATH}" == /* ]] || DB_PATH="${APP_DIR}/${DB_PATH}"

KEEP_DAYS="${HOMEBOT_BACKUP_KEEP_DAYS:-$(read_env_var "${ENV_FILE}" HOMEBOT_BACKUP_KEEP_DAYS || true)}"
KEEP_DAYS="${KEEP_DAYS:-14}"
HEALTH_URL="${HOMEBOT_HEALTH_URL:-$(read_env_var "${ENV_FILE}" HOMEBOT_HEALTH_URL || true)}"
HEALTH_URL="${HEALTH_URL:-http://127.0.0.1:5050/api/health}"
HEALTH_TIMEOUT="${HOMEBOT_HEALTH_TIMEOUT_SECONDS:-$(read_env_var "${ENV_FILE}" HOMEBOT_HEALTH_TIMEOUT_SECONDS || true)}"
HEALTH_TIMEOUT="${HEALTH_TIMEOUT:-30}"
# Normalize leading zeroes before arithmetic, and keep calculations in range.
if [[ ! "${HEALTH_TIMEOUT}" =~ ^[0-9]+$ ]]; then
  echo "ERROR: HOMEBOT_HEALTH_TIMEOUT_SECONDS must be a positive integer." >&2
  exit 1
fi
HEALTH_TIMEOUT="${HEALTH_TIMEOUT#"${HEALTH_TIMEOUT%%[!0]*}"}"
if [[ -z "${HEALTH_TIMEOUT}" || ${#HEALTH_TIMEOUT} -gt 9 ]]; then
  echo "ERROR: HOMEBOT_HEALTH_TIMEOUT_SECONDS must be a positive integer of at most 9 digits." >&2
  exit 1
fi
if ! command -v timeout >/dev/null 2>&1; then
  echo "ERROR: timeout is required to bound readiness polling." >&2
  exit 1
fi
DB_SNAPSHOT_PATH=""

snapshot_db() {
  local base stamp prefix suffix ext f name re n
  DB_SNAPSHOT_PATH=""
  if [[ ! -f "${DB_PATH}" ]]; then
    echo "==> No database at ${DB_PATH}; skipping pre-update snapshot."
    return 0
  fi
  mkdir -p -- "${BK_DIR}"
  base="${DB_PATH##*/}"
  stamp="$(date +%F-%H%M)"
  # Updater-only namespace so weekly/encrypted backups (${base}.${stamp}) are never touched.
  # Two updates in the same minute must not overwrite a snapshot or mix sidecars, so add
  # a numeric suffix until the whole main+wal+shm set is free.
  prefix="preupdate-${base}.${stamp}"
  suffix=""
  n=1
  while [[ -e "${BK_DIR}/${prefix}${suffix}" \
        || -e "${BK_DIR}/${prefix}${suffix}-wal" \
        || -e "${BK_DIR}/${prefix}${suffix}-shm" ]]; do
    suffix="-${n}"
    n=$((n + 1))
  done
  prefix="${prefix}${suffix}"
  cp -a "${DB_PATH}" "${BK_DIR}/${prefix}"
  # cp -a keeps the live DB mtime; mark the snapshot time instead (same as backup-homebot-sqlite.sh).
  touch "${BK_DIR}/${prefix}"
  for ext in wal shm; do
    if [[ -f "${DB_PATH}-${ext}" ]]; then
      cp -a "${DB_PATH}-${ext}" "${BK_DIR}/${prefix}-${ext}"
      touch "${BK_DIR}/${prefix}-${ext}"
    fi
  done
  DB_SNAPSHOT_PATH="${BK_DIR}/${prefix}"
  echo "==> Pre-update database snapshot: ${DB_SNAPSHOT_PATH}"

  # Prune only files this updater created:
  # preupdate-<base>.<YYYY-MM-DD-HHMM>[-N][-wal|-shm].
  # Retention disabled or not a positive integer: leave everything alone.
  if ! [[ "${KEEP_DAYS}" =~ ^[0-9]+$ ]] || [[ "${KEEP_DAYS}" =~ ^0+$ ]]; then
    return 0
  fi
  # Fail closed if the DB basename contains pattern metacharacters (find glob / regex).
  if [[ ! "${base}" =~ ^[A-Za-z0-9._-]+$ ]]; then
    echo "==> WARNING: database file name '${base}' has unusual characters; skipping pre-update snapshot prune." >&2
    return 0
  fi
  re="^preupdate-${base//./\\.}\\.[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{4}(-[0-9]+)?(-(wal|shm))?$"
  # Pruning is best effort; failing to create the snapshot above is still fatal.
  if ! find "${BK_DIR}" -maxdepth 1 -type f -name 'preupdate-*' -mtime "+${KEEP_DAYS}" -print0 |
    while IFS= read -r -d '' f; do
      name="${f##*/}"
      if [[ "${name}" =~ ${re} ]]; then
        rm -f -- "${f}" || exit 1
      fi
    done; then
    printf '==> WARNING: could not prune pre-update snapshots in %s; keeping the new snapshot and continuing.\n' "${BK_DIR}" >&2
  fi
}

wait_for_health() {
  local uptime ignored now deadline remaining limit status
  read -r uptime ignored </proc/uptime
  now="${uptime/./}"
  deadline=$((10#${now} + HEALTH_TIMEOUT * 100))
  echo "==> Waiting for ${SERVICE_NAME} readiness (up to ${HEALTH_TIMEOUT}s)..."
  while :; do
    read -r uptime ignored </proc/uptime
    now="${uptime/./}"
    remaining=$((deadline - 10#${now}))
    (( remaining > 0 )) || break
    printf -v limit '%d.%02d' "$((remaining / 100))" "$((remaining % 100))"
    if timeout "${limit}" systemctl is-active --quiet "${SERVICE_NAME}" 2>/dev/null; then
      read -r uptime ignored </proc/uptime
      now="${uptime/./}"
      remaining=$((deadline - 10#${now}))
      (( remaining > 0 )) || break
      if (( remaining > 200 )); then remaining=200; fi
      printf -v limit '%d.%02d' "$((remaining / 100))" "$((remaining % 100))"
      status="$(curl -q -sS --proto '=http,https' --max-time "${limit}" -o /dev/null -w '%{http_code}' -- "${HEALTH_URL}" 2>/dev/null)" || status=""
      if [[ "${status}" =~ ^2[0-9][0-9]$ ]]; then
        echo "==> Health check passed."
        return 0
      fi
    fi
    read -r uptime ignored </proc/uptime
    now="${uptime/./}"
    remaining=$((deadline - 10#${now}))
    (( remaining > 0 )) || break
    if (( remaining > 100 )); then remaining=100; fi
    printf -v limit '%d.%02d' "$((remaining / 100))" "$((remaining % 100))"
    sleep "${limit}"
  done
  echo "ERROR: ${SERVICE_NAME} was not active and healthy within ${HEALTH_TIMEOUT}s." >&2
  journalctl -u "${SERVICE_NAME}" -n 30 --no-pager >&2 || true
  return 1
}

print_recovery_instructions() {
  local reason="$1" stopped="$2" previous_note snapshot_note unit_note
  local retry_cmd inspect_cmd db_arg service_arg
  printf -v retry_cmd '%q' "${APP_DIR}/scripts/ubuntu/update-homebot.sh"
  printf -v inspect_cmd '%q %q %q' "${LIVE_DIR}" "${PREVIOUS_DIR}" "${APP_DIR}/publish.failed"
  printf -v db_arg '%q' "${DB_PATH}"
  printf -v service_arg '%q' "${SERVICE_NAME}"
  if [[ -f "${PREVIOUS_DIR}/${HOMEBOT_KNOWN_GOOD_MARKER}" ]]; then
    previous_note="${PREVIOUS_DIR} (known-good, not running)"
  elif [[ -d "${PREVIOUS_DIR}" ]]; then
    previous_note="${PREVIOUS_DIR} (present but NOT marked known-good)"
  else
    previous_note="none preserved"
  fi
  if [[ -n "${DB_SNAPSHOT_PATH}" ]]; then
    snapshot_note="${DB_SNAPSHOT_PATH}"
  else
    snapshot_note="none (database file was missing)"
  fi
  if [[ "${stopped}" -eq 1 ]]; then
    unit_note="The unit has been stopped; systemd will not restart it."
  else
    unit_note="WARNING: the unit was NOT confirmed stopped; systemd may restart it. Stop it manually."
  fi
  cat >&2 <<EOF

ERROR: the new build was started but failed (${reason}).
${unit_note}

Preserved for inspection:
  Failed new build:               ${LIVE_DIR}
  Last known-good build:          ${previous_note}
  Pre-update database snapshot:   ${snapshot_note}
  Live database (left untouched): ${DB_PATH}
  Service logs:                   journalctl -u ${service_arg} -n 100 --no-pager

The failed startup may already have written data or applied SQLite migrations.
Do NOT assume ${PREVIOUS_DIR} is compatible with the current database, and do NOT
automatically copy the snapshot over ${DB_PATH}. Verify database compatibility and
take your own backup before starting the older build manually.

To retry the update after fixing the cause:
  sudo bash ${retry_cmd}

To inspect without starting anything:
  ls -la -- ${inspect_cmd} 2>/dev/null
  sudo -u homebot sqlite3 -readonly ${db_arg} 'PRAGMA user_version; PRAGMA quick_check;'
EOF
}

fail_after_start() {
  local reason="$1" stopped=0
  failure_reported=1
  echo "ERROR: ${SERVICE_NAME} failed after the new build was started (${reason})." >&2
  # Stop, not restart: this cancels Restart=on-failure and leaves the failed build in place.
  if systemctl stop "${SERVICE_NAME}" 2>/dev/null; then
    if ! systemctl is-active --quiet "${SERVICE_NAME}" 2>/dev/null; then
      stopped=1
    fi
  else
    echo "WARNING: systemctl stop ${SERVICE_NAME} failed." >&2
  fi
  if [[ "${stopped}" -eq 0 ]]; then
    echo "WARNING: ${SERVICE_NAME} could not be confirmed stopped; systemd may restart it." >&2
  fi
  print_recovery_instructions "${reason}" "${stopped}"
  exit 1
}

initially_active=0
deploy_phase=0
stop_attempted=0
new_start_attempted=0
failure_reported=0
pre_update_live_id=""
pre_update_live_known=0

on_exit() {
  local status=$? current_id=""
  if [[ "${status}" -ne 0 ]]; then
    if [[ "${new_start_attempted}" -eq 1 ]]; then
      if [[ "${failure_reported}" -eq 0 ]]; then
        echo "Update failed (exit ${status}) after the new build was started; no automatic restart or database restore was performed." >&2
        printf 'Check: systemctl status %q; ls -la -- %q %q\n' "${SERVICE_NAME}" "${LIVE_DIR}" "${PREVIOUS_DIR}" >&2
      fi
    elif [[ "${deploy_phase}" -eq 0 ]]; then
      if [[ "${stop_attempted}" -eq 1 ]] && ! systemctl is-active --quiet "${SERVICE_NAME}" 2>/dev/null; then
        echo "Update aborted before the new build; ${SERVICE_NAME} is stopped. Inspect ${LIVE_DIR} before starting it." >&2
      else
        echo "Update aborted before stopping ${SERVICE_NAME}; the running service and build were left unchanged." >&2
      fi
    elif [[ "${initially_active}" -eq 1 ]]; then
      # Restart only the exact pre-update tree (same device/inode), never a fallback tree.
      if [[ -d "${LIVE_DIR}" ]]; then
        current_id="$(stat -c '%d:%i' "${LIVE_DIR}" 2>/dev/null || true)"
      fi
      if [[ "${pre_update_live_known}" -eq 1 && -n "${pre_update_live_id}" \
            && "${current_id}" == "${pre_update_live_id}" \
            && -f "${LIVE_DIR}/${HOMEBOT_KNOWN_GOOD_MARKER}" ]]; then
        echo "Update failed (exit ${status}); restarting ${SERVICE_NAME} on the restored pre-update build..." >&2
        systemctl start "${SERVICE_NAME}" || echo "ERROR: could not restart ${SERVICE_NAME}; start it manually." >&2
      else
        echo "Update failed (exit ${status}); no validated pre-update build was restored." >&2
        echo "Leaving ${SERVICE_NAME} stopped; inspect ${APP_DIR} before starting it." >&2
      fi
    else
      echo "Update failed (exit ${status}); ${SERVICE_NAME} was not running before the update and is left stopped." >&2
    fi
  fi
  exit "${status}"
}
trap on_exit EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Pull and build while the live service keeps running. If the deployment scripts
# changed on disk, restart from the checkout before any staging or service work.
if [[ "${HOMEBOT_UPDATER_REEXEC:-}" != 1 ]]; then
  pulled_updater="${APP_DIR}/scripts/ubuntu/update-homebot.sh"
  pulled_common="${APP_DIR}/scripts/ubuntu/_common.sh"
  for script in "${pulled_updater}" "${pulled_common}"; do
    if [[ ! -f "${script}" ]]; then
      printf 'ERROR: expected updater file %s is missing; aborting before stopping the service.\n' "${script}" >&2
      exit 1
    fi
  done
  before="$(sha256sum -- "${pulled_updater}" "${pulled_common}")"
  echo "==> git pull (${APP_DIR})"
  sudo -u homebot git -C "${APP_DIR}" pull --ff-only
  for script in "${pulled_updater}" "${pulled_common}"; do
    if [[ ! -f "${script}" ]]; then
      printf 'ERROR: upstream removed %s; aborting before stopping the service.\n' "${script}" >&2
      exit 1
    fi
  done
  after="$(sha256sum -- "${pulled_updater}" "${pulled_common}")"
  if [[ "${before}" != "${after}" ]]; then
    echo "==> Updater changed; continuing with the pulled scripts."
    HOMEBOT_UPDATER_REEXEC=1 exec "${BASH}" "${pulled_updater}" "$@"
  fi
fi

echo "==> script permissions"
ensure_script_executables "${APP_DIR}"

echo "==> dotnet publish (staging)"
stage_homebot "${APP_DIR}"

service_state="$(systemctl is-active "${SERVICE_NAME}" 2>/dev/null || true)"
case "${service_state}" in
  active) initially_active=1 ;;
  activating|reloading|deactivating)
    echo "==> ${SERVICE_NAME} is ${service_state}; it will be stopped before snapshot/swap." >&2
    ;;
  inactive|failed) ;;
  *)
    echo "ERROR: unsupported or unknown state for ${SERVICE_NAME}: '${service_state:-<empty>}'. Refusing to snapshot or swap." >&2
    exit 1
    ;;
esac

if [[ -d "${LIVE_DIR}" ]]; then
  pre_update_live_id="$(stat -c '%d:%i' "${LIVE_DIR}" 2>/dev/null || true)"
  if [[ -z "${pre_update_live_id}" ]]; then
    echo "ERROR: could not stat ${LIVE_DIR}; refusing to update without a pinned rollback identity." >&2
    exit 1
  fi
  if [[ -f "${LIVE_DIR}/${HOMEBOT_KNOWN_GOOD_MARKER}" ]]; then
    pre_update_live_known=1
    echo "==> ${LIVE_DIR} is already marked known-good."
  elif [[ "${initially_active}" -eq 1 ]]; then
    # Do not bless a build just because systemd says it is active. Validate it first;
    # if that fails, continue unmarked and without an automatic old-build restart.
    echo "==> Verifying the running build before using it as a rollback target..."
    if wait_for_health; then
      if ! touch "${LIVE_DIR}/${HOMEBOT_KNOWN_GOOD_MARKER}"; then
        echo "ERROR: could not mark ${LIVE_DIR} known-good; refusing to stop ${SERVICE_NAME}." >&2
        exit 1
      fi
      pre_update_live_known=1
      echo "==> Running build marked known-good."
    else
      echo "==> WARNING: running build did not pass readiness; continuing without an automatic rollback target." >&2
    fi
  fi
fi

case "${service_state}" in
  active|activating|reloading|deactivating)
    echo "==> Stopping ${SERVICE_NAME}..."
    stop_attempted=1
    if ! systemctl stop "${SERVICE_NAME}"; then
      echo "ERROR: could not stop ${SERVICE_NAME}; refusing to snapshot/swap under a running unit." >&2
      exit 1
    fi
    if systemctl is-active --quiet "${SERVICE_NAME}" 2>/dev/null; then
      echo "ERROR: ${SERVICE_NAME} is still active after stop; refusing to snapshot/swap." >&2
      exit 1
    fi
    ;;
esac
deploy_phase=1

snapshot_db

echo "==> Activating staged publish"
if ! activate_staged_homebot "${APP_DIR}"; then
  echo "ERROR: could not activate the staged build; the previous build was restored if possible." >&2
  exit 1
fi

echo "==> Starting ${SERVICE_NAME}..."
new_start_attempted=1
if ! systemctl start "${SERVICE_NAME}"; then
  fail_after_start "systemctl start failed"
fi

if ! wait_for_health; then
  fail_after_start "readiness check failed"
fi

if ! touch "${LIVE_DIR}/${HOMEBOT_KNOWN_GOOD_MARKER}"; then
  echo "ERROR: the new build is healthy but could not be marked known-good; leaving it running." >&2
  failure_reported=1
  exit 1
fi
systemctl --no-pager status "${SERVICE_NAME}" || true

echo ""
echo "Done."
