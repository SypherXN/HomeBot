#!/usr/bin/env bash
# Regression fixture for snapshot_db() in scripts/ubuntu/update-homebot.sh (issue #2).
# Sources only the real snapshot_db() function; uses a throwaway mktemp tree.
# No sudo, git, systemd or network.
set -euo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/update-homebot.sh"
[[ -f "$SCRIPT" ]] || { echo "FAIL: missing $SCRIPT" >&2; exit 1; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# Fix the minute so same-minute collision handling is deterministic.
BIN="$WORK/bin"; mkdir -p "$BIN"
REAL_DATE="$(command -v date)"
cat >"$BIN/date" <<EOF
#!/usr/bin/env bash
if [[ "\$*" == "+%F-%H%M" ]]; then echo 2026-01-01-1200; exit 0; fi
exec "${REAL_DATE}" "\$@"
EOF
chmod +x "$BIN/date"
PATH="$BIN:$PATH"

# Load only the real snapshot_db() body from the updater.
eval "$(sed -n '/^snapshot_db() {/,/^}/p' "$SCRIPT" | tr -d '\r')"
declare -F snapshot_db >/dev/null || { echo "FAIL: could not extract snapshot_db" >&2; exit 1; }

fail=0
expect_kept()   { [[ -e "$1" ]] || { echo "FAIL: should be kept: $1"; fail=1; }; }
expect_gone()   { [[ ! -e "$1" ]] || { echo "FAIL: should be pruned: $1"; fail=1; }; }
expect_content(){ [[ "$(cat "$1" 2>/dev/null || true)" == "$2" ]] || { echo "FAIL: content of $1 != '$2'"; fail=1; }; }
age()           { touch -t 202001010000 "$@"; }

# --- Scenario 1: normal prune + fresh capture ------------------------------
d1="$WORK/s1"; BK_DIR="$d1/backups"; DB_PATH="$d1/homebot.db"
mkdir -p "$BK_DIR"
printf 'live-db'  > "$DB_PATH"
printf 'live-wal' > "$DB_PATH-wal"
printf 'live-shm' > "$DB_PATH-shm"

# Aged files the updater created -> must be pruned (main + paired sidecars).
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000";     age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-wal"; age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-wal"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-shm"; age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-shm"
# Same-minute collision suffix (main + sidecars) -> also ours, must be pruned.
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1";      age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1-wal";  age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1-wal"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1-shm";  age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1-shm"

# Aged files that are NOT ours -> must survive.
: > "$BK_DIR/homebot.db.2020-01-01-0000";                 age "$BK_DIR/homebot.db.2020-01-01-0000"            # weekly
: > "$BK_DIR/homebot.db.2020-01-01-0000.gpg";             age "$BK_DIR/homebot.db.2020-01-01-0000.gpg"        # encrypted weekly
: > "$BK_DIR/homebot.db.2020-01-01-0000-wal";             age "$BK_DIR/homebot.db.2020-01-01-0000-wal"        # weekly sidecar
: > "$BK_DIR/unrelated-notes.txt";                        age "$BK_DIR/unrelated-notes.txt"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000.extra"; age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000.extra"
: > "$BK_DIR/preupdate-homebot.dbX2020-01-01-0000";       age "$BK_DIR/preupdate-homebot.dbX2020-01-01-0000"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1.extra"; age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1.extra"
# Recent updater snapshot -> must survive.
: > "$BK_DIR/preupdate-homebot.db.2020-06-01-1200"

KEEP_DAYS=14
snapshot_db

expect_gone "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"
expect_gone "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-wal"
expect_gone "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-shm"
expect_gone "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1"
expect_gone "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1-wal"
expect_gone "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1-shm"
expect_kept "$BK_DIR/homebot.db.2020-01-01-0000"
expect_kept "$BK_DIR/homebot.db.2020-01-01-0000.gpg"
expect_kept "$BK_DIR/homebot.db.2020-01-01-0000-wal"
expect_kept "$BK_DIR/unrelated-notes.txt"
expect_kept "$BK_DIR/preupdate-homebot.db.2020-01-01-0000.extra"
expect_kept "$BK_DIR/preupdate-homebot.dbX2020-01-01-0000"
expect_kept "$BK_DIR/preupdate-homebot.db.2020-01-01-0000-1.extra"
expect_kept "$BK_DIR/preupdate-homebot.db.2020-06-01-1200"

# Fresh capture: names, contents and sidecars.
newdb=""
for f in "$BK_DIR"/preupdate-homebot.db.*; do
  [[ -f "$f" ]] || continue
  [[ "$(cat "$f")" == "live-db" ]] && newdb="$f"
done
[[ -n "$newdb" ]] || { echo "FAIL: no new pre-update snapshot captured"; fail=1; }
if [[ -n "$newdb" ]]; then
  [[ "$(basename "$newdb")" =~ ^preupdate-homebot\.db\.[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{4}(-[0-9]+)?$ ]] \
    || { echo "FAIL: snapshot name shape: $(basename "$newdb")"; fail=1; }
  expect_content "$newdb" live-db
  expect_content "$newdb-wal" live-wal
  expect_content "$newdb-shm" live-shm
fi

# --- Scenario 2: retention disabled (0) -> prune skipped -------------------
d2="$WORK/s2"; BK_DIR="$d2/backups"; DB_PATH="$d2/homebot.db"; mkdir -p "$BK_DIR"
printf 'db2' > "$DB_PATH"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"; age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"
KEEP_DAYS=0
snapshot_db
expect_kept "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"

# --- Scenario 3: retention invalid -> prune skipped ------------------------
d3="$WORK/s3"; BK_DIR="$d3/backups"; DB_PATH="$d3/homebot.db"; mkdir -p "$BK_DIR"
printf 'db3' > "$DB_PATH"
: > "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"; age "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"
KEEP_DAYS=notanumber
snapshot_db
expect_kept "$BK_DIR/preupdate-homebot.db.2020-01-01-0000"

# --- Scenario 4: metacharacter basename -> fail closed, no over-broad prune -
d4="$WORK/s4"; BK_DIR="$d4/backups"; DB_PATH="$d4/homebot*.db"; mkdir -p "$BK_DIR"
printf 'db4' > "$DB_PATH"
: > "$BK_DIR/preupdate-homebot*.db.2020-01-01-0000"; age "$BK_DIR/preupdate-homebot*.db.2020-01-01-0000"
KEEP_DAYS=14
snapshot_db 2>"$WORK/warn.txt"
expect_kept "$BK_DIR/preupdate-homebot*.db.2020-01-01-0000"
grep -q 'skipping pre-update snapshot prune' "$WORK/warn.txt" \
  || { echo "FAIL: expected fail-closed warning for metachar basename"; fail=1; }

# --- Scenario 5: same-minute captures get a unique suffix ------------------
d5="$WORK/s5"; BK_DIR="$d5/backups"; DB_PATH="$d5/homebot.db"; mkdir -p "$BK_DIR"
printf 'live-5' > "$DB_PATH"
printf 'wal-5'  > "$DB_PATH-wal"
printf 'shm-5'  > "$DB_PATH-shm"
KEEP_DAYS=14
snapshot_db
snapshot_db
for pair in "preupdate-homebot.db.2026-01-01-1200" "preupdate-homebot.db.2026-01-01-1200-1"; do
  expect_content "$BK_DIR/$pair" live-5
  expect_content "$BK_DIR/$pair-wal" wal-5
  expect_content "$BK_DIR/$pair-shm" shm-5
done

# --- Scenario 6: a lone sidecar must not be adopted by a new capture --------
d6="$WORK/s6"; BK_DIR="$d6/backups"; DB_PATH="$d6/homebot.db"; mkdir -p "$BK_DIR"
printf 'live-6' > "$DB_PATH"
printf 'wal-6'  > "$DB_PATH-wal"
printf 'old-sidecar' > "$BK_DIR/preupdate-homebot.db.2026-01-01-1200-wal"
snapshot_db
# The new capture must use -1 so the pre-existing sidecar is never mixed in.
expect_content "$BK_DIR/preupdate-homebot.db.2026-01-01-1200-1" live-6
expect_content "$BK_DIR/preupdate-homebot.db.2026-01-01-1200-1-wal" wal-6
expect_content "$BK_DIR/preupdate-homebot.db.2026-01-01-1200-wal" old-sidecar

if [[ "$fail" -ne 0 ]]; then echo "RESULT: FAIL" >&2; exit 1; fi
echo "RESULT: PASS"
