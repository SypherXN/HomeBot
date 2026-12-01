#!/usr/bin/env bash
# Restore HomeBot SQLite from a local backup file (dry-run by default).
# Usage:
#   sudo bash scripts/restore-homebot-backup.sh /path/to/homebot-YYYYMMDD.db [--apply]
# Env: APP_DIR, BACKUP_FILE, SERVICE_NAME (same as backup-homebot-sqlite.sh)
# Requires the sqlite3 CLI to verify the backup before anything is replaced.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=ubuntu/_common.sh
source "${SCRIPT_DIR}/ubuntu/_common.sh"

BACKUP_FILE="${1:-}"
APPLY="${2:-}"
APP_DIR="${HOMEBOT_APP_DIR:-/opt/homebot/app}"
SERVICE="${HOMEBOT_SERVICE_NAME:-homebot.service}"
ENV_FILE="${APP_DIR}/.env"

# Resolve the SQLite file the same way update-homebot.sh does:
# HOMEBOT_DATABASE_PATH from the environment or .env (bare path or "Data Source=...").
DB_PATH="${HOMEBOT_DATABASE_PATH:-$(read_env_var "${ENV_FILE}" HOMEBOT_DATABASE_PATH || true)}"
DB_PATH="${DB_PATH:-${APP_DIR}/homebot.db}"
if [[ "${DB_PATH,,}" == "data source="* ]]; then
  DB_PATH="${DB_PATH:12}"
  DB_PATH="${DB_PATH%%;*}"
fi
[[ "${DB_PATH}" == /* ]] || DB_PATH="${APP_DIR}/${DB_PATH}"
LIVE_DB="${DB_PATH}"
NEW_DB="${LIVE_DB}.restore-new"
stopped=0
# 1 while the live -wal/-shm have been deleted but the restored main file is not yet in place.
sidecars_removed=0
ROLLBACK=""
ROLLBACK_EXTS=()

if [[ -z "${BACKUP_FILE}" || ! -f "${BACKUP_FILE}" ]]; then
  echo "Usage: sudo bash $0 /path/to/backup.db [--apply]" >&2
  exit 1
fi

echo "Restore plan:"
echo "  Backup file: ${BACKUP_FILE}"
echo "  Live DB:     ${LIVE_DB}"
echo "  Service:     ${SERVICE}"

if ! command -v sqlite3 >/dev/null 2>&1; then
  echo "sqlite3 CLI not found; cannot verify the backup. Install: sudo apt install -y sqlite3" >&2
  exit 1
fi

# Verify a private copy, never the original: sqlite3 recovery rewrites the file it opens.
STAGE_DIR="$(mktemp -d)"
cleanup() {
  local status=$?
  rm -rf "${STAGE_DIR}"
  rm -f "${NEW_DB}"
  # Failed after the old WAL was removed but before the new main DB was installed: the old
  # main file is still live, so put its WAL back (from the rollback copy) or its committed
  # but uncheckpointed pages would be lost on the next start.
  if [[ "${status}" -ne 0 && "${sidecars_removed}" -eq 1 ]]; then
    for ext in ${ROLLBACK_EXTS[@]+"${ROLLBACK_EXTS[@]}"}; do
      cp -a "${ROLLBACK}${ext}" "${LIVE_DB}${ext}" \
        || echo "ERROR: could not restore ${LIVE_DB}${ext} from ${ROLLBACK}${ext}" >&2
    done
  fi
  # A failure after the service was stopped must not leave HomeBot down.
  if [[ "${status}" -ne 0 && "${stopped}" -eq 1 ]] && ! systemctl is-active --quiet "${SERVICE}"; then
    echo "Restore failed with ${SERVICE} stopped; attempting to start it..." >&2
    systemctl start "${SERVICE}" || echo "ERROR: ${SERVICE} is still down; start it manually." >&2
  fi
  exit "$status"
}
trap cleanup EXIT
STAGED="${STAGE_DIR}/$(basename "${BACKUP_FILE}")"
cp -a "${BACKUP_FILE}" "${STAGED}"
for ext in -wal -shm; do
  if [[ -f "${BACKUP_FILE}${ext}" ]]; then
    cp -a "${BACKUP_FILE}${ext}" "${STAGED}${ext}"
  fi
done

echo "==> Verifying backup copy..."
if ! table_count="$(sqlite3 "${STAGED}" "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='BudgetTransactions';" 2>&1)"; then
  echo "ABORT: cannot read ${BACKUP_FILE} as SQLite: ${table_count}" >&2
  exit 1
fi
if [[ "${table_count}" != "1" ]]; then
  echo "ABORT: ${BACKUP_FILE} has no BudgetTransactions table; not a HomeBot database." >&2
  exit 1
fi

if ! integrity="$(sqlite3 "${STAGED}" "PRAGMA quick_check;" 2>&1)"; then
  echo "ABORT: PRAGMA quick_check failed on ${BACKUP_FILE}: ${integrity}" >&2
  exit 1
fi
if [[ "${integrity}" != "ok" ]]; then
  echo "ABORT: PRAGMA quick_check on ${BACKUP_FILE} returned:" >&2
  echo "${integrity}" >&2
  exit 1
fi
echo "==> quick_check: ok"

if [[ "${APPLY}" != "--apply" ]]; then
  echo ""
  echo "Dry run only. Re-run with --apply to stop service, replace DB, and restart."
  exit 0
fi

echo "Stopping ${SERVICE}..."
systemctl stop "${SERVICE}"
stopped=1

TS="$(date -u +%Y%m%dT%H%M%SZ)"
ROLLBACK="${LIVE_DB}.pre-restore.${TS}"
if [[ -f "${LIVE_DB}" ]]; then
  cp -a "${LIVE_DB}" "${ROLLBACK}"
  for ext in -wal -shm; do
    if [[ -f "${LIVE_DB}${ext}" ]]; then
      cp -a "${LIVE_DB}${ext}" "${ROLLBACK}${ext}"
      ROLLBACK_EXTS+=("${ext}")
    fi
  done
  echo "Saved rollback copy: ${ROLLBACK} (main${ROLLBACK_EXTS[*]:+ ${ROLLBACK_EXTS[*]}})"
else
  echo "No live DB at ${LIVE_DB}; nothing to roll back to."
fi

# Drop the old WAL/SHM now, while the service is stopped and the rollback copy above already
# holds them. If they outlived the main-file swap, SQLite would replay the previous database's
# checksum-valid frames into the restored file. (cleanup() puts them back if we fail before
# the swap below.)
sidecars_removed=1
rm -f "${LIVE_DB}-wal" "${LIVE_DB}-shm"

# Install the verified staged copy. Write a private file next to the live DB, then
# rename it into place (same filesystem) so a failed copy can never truncate the live DB.
cp "${STAGED}" "${NEW_DB}"
mv -f "${NEW_DB}" "${LIVE_DB}"
sidecars_removed=0
for ext in -wal -shm; do
  if [[ -f "${STAGED}${ext}" ]]; then
    cp "${STAGED}${ext}" "${LIVE_DB}${ext}"
  fi
done
if id homebot >/dev/null 2>&1; then
  chown homebot:homebot "${LIVE_DB}" "${LIVE_DB}"-wal "${LIVE_DB}"-shm 2>/dev/null || true
fi

echo "Starting ${SERVICE}..."
systemctl start "${SERVICE}" || true
up=0
for _ in $(seq 1 20); do
  if systemctl is-active --quiet "${SERVICE}"; then
    up=1
    break
  fi
  sleep 1
done

if [[ "${up}" -ne 1 ]]; then
  echo "ERROR: ${SERVICE} did not become active within 20s after restore." >&2
  echo "  Check: journalctl -u ${SERVICE} -n 50 --no-pager" >&2
  if [[ -f "${ROLLBACK}" ]]; then
    echo "  Roll back:" >&2
    echo "    sudo systemctl stop ${SERVICE}" >&2
    echo "    sudo cp -a '${ROLLBACK}' '${LIVE_DB}'" >&2
    for ext in "${ROLLBACK_EXTS[@]}"; do
      echo "    sudo cp -a '${ROLLBACK}${ext}' '${LIVE_DB}${ext}'" >&2
    done
    echo "    sudo systemctl start ${SERVICE}" >&2
  else
    echo "  No rollback copy exists; the previous DB was already absent." >&2
  fi
  stopped=0
  exit 1
fi

echo "Restore complete; ${SERVICE} is active."
