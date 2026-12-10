#!/usr/bin/env bash
# Offline regression fixture for update-homebot.sh rollback/recovery behavior (issue #3).
# Runs the real updater against a throwaway tree with stub sudo/systemctl/dotnet/curl.
# No sudo, git, systemd, network or live paths are touched.
set -uo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/update-homebot.sh"
[[ -f "$SCRIPT" ]] || { echo "FAIL: missing $SCRIPT" >&2; exit 1; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
BIN="$WORK/bin"
mkdir -p "$BIN"
MARKER=".homebot-known-good"
REAL_MV="$(command -v mv)"
REAL_DATE="$(command -v date)"
REAL_FIND="$(command -v find)"
REAL_RM="$(command -v rm)"

fail=0
ok()    { printf 'ok   %s\n' "$1"; }
bad()   { printf 'FAIL %s\n' "$1" >&2; fail=1; }
check() { local name="$1"; shift; if "$@"; then ok "$name"; else bad "$name"; fi; }
expect_status() { local got="$1" want="$2"; [[ "$got" -eq "$want" ]] && ok "exit $want" || bad "exit $got (want $want)"; }
expect_file()   { [[ -f "$1" ]] && ok "file $2" || bad "missing $2 ($1)"; }
expect_no_file(){ [[ ! -e "$1" ]] && ok "absent $2" || bad "unexpected $2 ($1)"; }
expect_content(){ local got; got="$(cat "$1" 2>/dev/null || true)"; [[ "$got" == "$2" ]] && ok "$3" || bad "$3 ('$got' != '$2')"; }
expect_grep()   { grep -qF -- "$2" "$1" && ok "$3" || bad "$3 (not in $1)"; }
expect_no_grep(){ ! grep -qF -- "$2" "$1" && ok "$3" || bad "$3 (found in $1)"; }
count()         { grep -cF -- "$2" "$1" 2>/dev/null || true; }

# --- stubs -----------------------------------------------------------------
cat >"$BIN/id" <<'EOF'
#!/usr/bin/env bash
echo 0
EOF
cat >"$BIN/sudo" <<'EOF'
#!/usr/bin/env bash
if [[ "${1:-}" == "-u" ]]; then shift 2; fi
exec "$@"
EOF
cat >"$BIN/git" <<'EOF'
#!/usr/bin/env bash
set -eu
[[ "$#" == 4 && "$1" == -C && "$2" == "$HOMEBOT_APP_DIR" && "$3" == pull && "$4" == --ff-only ]]
echo pull >>"$STUB_LOG"
case "${PULL_CHANGES:-}" in
  fail) exit 1 ;;
  remove-common) rm -- "$2/scripts/ubuntu/_common.sh"; exit 0 ;;
  updater) target=update-homebot.sh ;;
  common) target=_common.sh ;;
  *) exit 0 ;;
esac
cat >>"$2/scripts/ubuntu/$target" <<'SCRIPT'

printf 'pulled copy: guard=%s, argc=%s, arg1=<%s>, arg2=<%s>\n' \
  "${HOMEBOT_UPDATER_REEXEC:-}" "$#" "$1" "$2"
SCRIPT
EOF
cat >"$BIN/dotnet" <<'EOF'
#!/usr/bin/env bash
[[ "$PWD" == "$HOMEBOT_APP_DIR" ]] || exit 2
printf 'publish guard=%s\n' "${HOMEBOT_UPDATER_REEXEC:-}" >>"$STUB_LOG"
out=""
while [[ $# -gt 0 ]]; do
  case "$1" in -o) out="$2"; shift 2 ;; *) shift ;; esac
done
if [[ "${PUBLISH_FAIL:-0}" == "1" ]]; then
  echo "dotnet: simulated publish failure" >&2
  exit 1
fi
[[ -n "$out" ]] || { echo "dotnet: missing -o" >&2; exit 2; }
mkdir -p "$out"
printf '%s' "${PUBLISH_CONTENT:-new-build}" >"$out/HomeBot.dll"
printf '%s' "${PUBLISH_CONTENT:-new-build}" >"$out/build-id"
EOF
cat >"$BIN/systemctl" <<'EOF'
#!/usr/bin/env bash
state="${STUB_STATE:?}"; log="${STUB_LOG:?}"
cmd="${1:-}"; shift || true
case "$cmd" in
  is-active)
    s="$(cat "$state" 2>/dev/null || echo inactive)"
    if [[ "${1:-}" == "--quiet" ]]; then [[ "$s" == "active" ]]; else echo "$s"; [[ "$s" == "active" ]]; fi
    ;;
  start)
    echo start >>"$log"
    if [[ "${DB_WRITE:-0}" == 1 ]]; then
      printf 'post-start-db' >"$HOMEBOT_APP_DIR/homebot.db"
      printf 'post-start-wal' >"$HOMEBOT_APP_DIR/homebot.db-wal"
    fi
    if [[ "${FAIL_START:-0}" == "1" ]]; then echo failed >"$state"; echo "systemctl: simulated start failure" >&2; exit 1; fi
    echo active >"$state"
    ;;
  stop)
    echo stop >>"$log"
    if [[ "${FAIL_STOP:-0}" == "1" ]]; then echo "systemctl: simulated stop failure" >&2; exit 1; fi
    echo inactive >"$state"
    ;;
  status) echo "simulated status"; exit 0 ;;
  *) exit 0 ;;
esac
EOF
cat >"$BIN/flock" <<'EOF'
#!/usr/bin/env bash
echo flock >>"${STUB_LOG:?}"
[[ "${FAIL_LOCK:-0}" == "1" ]] && exit 1
if [[ -n "${PULL_CHANGES:-}" ]]; then
  [[ "$*" == "-n 9" && /dev/fd/9 -ef "$HOMEBOT_APP_DIR/.update-homebot.lock" ]] || exit 2
  # A newly opened fd would read this from byte zero; the inherited fd is at EOF.
  if [[ "${HOMEBOT_UPDATER_REEXEC:-}" == 1 ]]; then
    if IFS= read -r -u 9 lock_probe; then exit 2; fi
  else
    printf 'lock handoff probe\n' >&9 || exit 2
  fi
fi
exit 0
EOF
cat >"$BIN/touch" <<EOF
#!/usr/bin/env bash
if [[ "\${FAIL_MARKER_TOUCH:-0}" == "1" && "\${1##*/}" == "${MARKER}" ]]; then
  echo "touch: simulated marker failure" >&2
  exit 1
fi
exec "$(command -v touch)" "\$@"
EOF
cat >"$BIN/curl" <<'EOF'
#!/usr/bin/env bash
echo curl >>"${STUB_LOG:?}"
url="${@: -1}"
while [[ $# -gt 0 ]]; do
  case "$1" in
    -L|--location) exit 2 ;;
    --max-time) printf 'probe %s %s\n' "$2" "$url" >>"$STUB_LOG"; shift ;;
    --) break ;;
  esac
  shift
done
[[ "${FAIL_HEALTH:-0}" == "1" ]] && exit 7
printf '%s' "${HEALTH_CODE:-200}"
EOF
cat >"$BIN/journalctl" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
cat >"$BIN/date" <<EOF
#!/usr/bin/env bash
if [[ "\$*" == "+%F-%H%M" ]]; then echo 2026-01-01-1200; exit 0; fi
exec "${REAL_DATE}" "\$@"
EOF
cat >"$BIN/mv" <<EOF
#!/usr/bin/env bash
if [[ "\${FAIL_SWAP:-0}" == "1" && "\${1##*/}" == "publish.new" && "\${2##*/}" == "publish" ]]; then
  echo "mv: simulated swap failure" >&2
  exit 1
fi
exec "${REAL_MV}" "\$@"
EOF
cat >"$BIN/find" <<EOF
#!/usr/bin/env bash
if [[ "\${PRUNE_FAIL:-}" == find && " \$* " == *" -mtime "* ]]; then exit 1; fi
exec "$REAL_FIND" "\$@"
EOF
cat >"$BIN/rm" <<EOF
#!/usr/bin/env bash
if [[ "\${PRUNE_FAIL:-}" == rm && "\${*: -1}" == */preupdate-* ]]; then exit 1; fi
exec "$REAL_RM" "\$@"
EOF
chmod +x "$BIN"/*

# --- fixture ---------------------------------------------------------------
new_env() {
  CASE="$WORK/$1"; ROOT="$CASE/root"; APP="$ROOT/app"
  STATE="$CASE/systemd.state"; LOG="$CASE/systemctl.log"; OUT="$CASE/out.log"
  mkdir -p "$APP/.git" "$APP/scripts/ubuntu" "$ROOT/backups" "$CASE"
  cp "$SCRIPT" "${SCRIPT%/*}/_common.sh" "$APP/scripts/ubuntu/"
  printf '#!/usr/bin/env bash\ntrue\n' >"$APP/scripts/noop.sh"
  cat >"$APP/.env" <<EOF
DISCORD_TOKEN=test-token
DISCORD_GUILD_ID=123
HOMEBOT_API_ENABLED=true
HOMEBOT_API_TOKEN=test-api-token
HOMEBOT_WEB_JWT_SECRET=01234567890123456789012345678901
HOMEBOT_DATABASE_PATH=$APP/homebot.db
HOMEBOT_BACKUP_DIR=$ROOT/backups
EOF
  export HOMEBOT_APP_DIR="$APP" HOMEBOT_INSTALL_ROOT="$ROOT" HOMEBOT_SERVICE_NAME=homebot.service
  export STUB_STATE="$STATE" STUB_LOG="$LOG"
  unset FAIL_START FAIL_HEALTH FAIL_SWAP FAIL_STOP FAIL_LOCK FAIL_MARKER_TOUCH PUBLISH_FAIL PUBLISH_CONTENT
  unset DB_WRITE PRUNE_FAIL PULL_CHANGES HOMEBOT_UPDATER_REEXEC
  unset HEALTH_CODE HOMEBOT_BACKUP_DIR HOMEBOT_BACKUP_KEEP_DAYS HOMEBOT_HEALTH_URL HOMEBOT_HEALTH_TIMEOUT_SECONDS
  : >"$LOG"
}
seed_active_build() { mkdir -p "$APP/publish"; printf '%s' "$1" >"$APP/publish/HomeBot.dll"; }
seed_inactive_build() { seed_active_build "$1"; echo inactive >"$STATE"; }
seed_db() { printf 'LIVE-DB' >"$APP/homebot.db"; printf 'LIVE-WAL' >"$APP/homebot.db-wal"; printf 'LIVE-SHM' >"$APP/homebot.db-shm"; }
snapshot_mains() { find "$ROOT/backups" -maxdepth 1 -type f -name 'preupdate-homebot.db.20*' ! -name '*-wal' ! -name '*-shm' | wc -l; }
run_update() {
  : >"$LOG"
  ( export PATH="$BIN:$PATH"
    if [[ "${FAIL_HEALTH:-0}" == "1" ]]; then export HOMEBOT_HEALTH_TIMEOUT_SECONDS=1; fi
    bash "$APP/scripts/ubuntu/update-homebot.sh" "$@" ) >"$OUT" 2>&1
  return $?
}
run_update_no_curl() {
  : >"$LOG"
  ( export PATH="$BIN:$PATH"
    command() { if [[ "${1:-}" == "-v" && "${2:-}" == "curl" ]]; then return 1; fi; builtin command "$@"; }
    export -f command
    bash "$APP/scripts/ubuntu/update-homebot.sh" ) >"$OUT" 2>&1
  return $?
}

# --- 1: success keeps a validated rollback target --------------------------
new_env success
seed_active_build good0; seed_db; echo active >"$STATE"
run_update; expect_status $? 0
expect_content "$APP/publish/HomeBot.dll" new-build "new build is live"
expect_file "$APP/publish/$MARKER" "new build marked known-good"
expect_content "$APP/publish.old/HomeBot.dll" good0 "old build kept as rollback"
expect_file "$APP/publish.old/$MARKER" "rollback tree marked known-good"
expect_content "$APP/homebot.db" LIVE-DB "live DB untouched"
expect_content "$APP/homebot.db-wal" LIVE-WAL "live WAL untouched"
check "one DB snapshot" test "$(snapshot_mains)" -eq 1
check "stop before start" test "$(grep -nF stop "$LOG" | cut -d: -f1)" -lt "$(grep -nF start "$LOG" | cut -d: -f1)"
expect_grep "$OUT" "Health check passed" "readiness checked"
expect_grep "$OUT" "up to 30s" "default readiness timeout"
expect_grep "$LOG" "http://127.0.0.1:5050/api/health" "default readiness URL"

# --- 2: publish failure leaves the running build alone ----------------------
new_env publish-fail
seed_active_build good0; seed_db; echo active >"$STATE"
export PUBLISH_FAIL=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "live build unchanged"
check "service still active" test "$(cat "$STATE")" = active
expect_no_grep "$LOG" stop "service never stopped"
check "no snapshot taken" test "$(snapshot_mains)" -eq 0

# --- 3: swap failure, initially active -> restore + restart old build ------
new_env swap-active
seed_active_build good0; seed_db; echo active >"$STATE"
export FAIL_SWAP=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "old build restored"
expect_file "$APP/publish/$MARKER" "restored build still known-good"
expect_no_file "$APP/publish.old" "no stale rollback slot"
check "recovery start happened" test "$(count "$LOG" start)" -eq 1
check "service active again" test "$(cat "$STATE")" = active
expect_grep "$OUT" "restarting homebot.service" "recovery restart reported"

# --- 4: swap failure, initially inactive -> no recovery start ---------------
new_env swap-inactive
seed_active_build good0; seed_db; echo inactive >"$STATE"
export FAIL_SWAP=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "old build restored"
check "service left inactive" test "$(cat "$STATE")" = inactive
expect_no_grep "$LOG" start "no recovery start"

# --- 5: failed start stops the unit and preserves every artifact ------------
new_env start-fail
seed_active_build good0; seed_db; echo active >"$STATE"
export PUBLISH_CONTENT=bad1 FAIL_START=1 DB_WRITE=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" bad1 "failed build preserved in publish"
expect_no_file "$APP/publish/$MARKER" "failed build not marked known-good"
expect_content "$APP/publish.old/HomeBot.dll" good0 "known-good build preserved"
expect_file "$APP/publish.old/$MARKER" "known-good marker preserved"
expect_content "$APP/homebot.db" post-start-db "live DB write not reverted after failed start"
expect_content "$APP/homebot.db-wal" post-start-wal "live WAL write not reverted after failed start"
snap="$(find "$ROOT/backups" -maxdepth 1 -type f -name 'preupdate-homebot.db.20*' ! -name '*-wal' ! -name '*-shm' -print -quit)"
expect_content "$snap" LIVE-DB "pre-update snapshot preserved"
expect_content "$snap-wal" LIVE-WAL "pre-update WAL snapshot preserved"
expect_content "$snap-shm" LIVE-SHM "pre-update SHM snapshot preserved"
check "unit left inactive" test "$(cat "$STATE")" = inactive
check "only the new start was attempted" test "$(count "$LOG" start)" -eq 1
check "initial stop plus failure stop" test "$(count "$LOG" stop)" -eq 2
expect_grep "$OUT" "Preserved for inspection" "recovery paths printed"
expect_grep "$OUT" "Verify database compatibility" "DB compatibility warning printed"
expect_grep "$OUT" "$APP/publish.old" "known-good path printed"

# --- 6: failed readiness stops the new build too ----------------------------
new_env health-fail
seed_active_build good0; seed_db; echo active >"$STATE"
touch "$APP/publish/$MARKER"
export PUBLISH_CONTENT=bad2 HEALTH_CODE=503 HOMEBOT_HEALTH_TIMEOUT_SECONDS=1 DB_WRITE=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" bad2 "unhealthy build preserved"
expect_content "$APP/publish.old/HomeBot.dll" good0 "known-good build preserved"
expect_content "$APP/homebot.db" post-start-db "live DB write not reverted after failed readiness"
expect_content "$APP/homebot.db-wal" post-start-wal "live WAL write not reverted after failed readiness"
expect_content "$ROOT/backups/preupdate-homebot.db.2026-01-01-1200" LIVE-DB "readiness failure preserves original snapshot"
check "unit stopped after health failure" test "$(cat "$STATE")" = inactive
check "only the new start was attempted" test "$(count "$LOG" start)" -eq 1
check "readiness was actually probed" test "$(count "$LOG" curl)" -ge 1
expect_grep "$OUT" "readiness check failed" "readiness failure reported"
expect_grep "$OUT" "within 1s" "HTTP 503 persists until the readiness deadline"
expect_grep "$OUT" "Verify database compatibility" "readiness failure prints recovery instructions"

# --- 7: consecutive failures keep last known-good, never auto-restart old ---
new_env retries
seed_active_build good0; seed_db; echo active >"$STATE"
export PUBLISH_CONTENT=good1
run_update; expect_status $? 0
expect_content "$APP/publish/HomeBot.dll" good1 "baseline update succeeded"
check "baseline marked known-good" test -f "$APP/publish/$MARKER"

export PUBLISH_CONTENT=bad1 FAIL_START=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" bad1 "first failure left in publish"
expect_no_file "$APP/publish/$MARKER" "first failure not marked known-good"
expect_content "$APP/publish.old/HomeBot.dll" good1 "rollback target stayed at last known-good"
expect_file "$APP/publish.old/$MARKER" "rollback target still marked"
expect_content "$APP/publish.failed/HomeBot.dll" good0 "superseded build preserved for inspection"
check "failure 1 did not restart the old build" test "$(count "$LOG" start)" -eq 1

export PUBLISH_CONTENT=bad2
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" bad2 "second failure left in publish"
expect_content "$APP/publish.old/HomeBot.dll" good1 "known-good still last validated build"
expect_file "$APP/publish.old/$MARKER" "known-good marker survived retry"
expect_content "$APP/publish.failed/HomeBot.dll" bad1 "failed build preserved, not promoted"
check "failure 2 did not restart the old build" test "$(count "$LOG" start)" -eq 1
expect_content "$APP/homebot.db" LIVE-DB "live DB untouched across retries"
check "same-minute snapshots did not collide" test "$(snapshot_mains)" -eq 3

# --- 8: state left by an older updater must not promote the unvalidated live -
new_env legacy-unmarked
seed_active_build bad-old; seed_db; echo inactive >"$STATE"
mkdir -p "$APP/publish.old"; printf 'good-old' >"$APP/publish.old/HomeBot.dll"
export PUBLISH_CONTENT=bad-new FAIL_START=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" bad-new "new attempt left in publish"
expect_content "$APP/publish.old/HomeBot.dll" good-old "unmarked older tree kept as rollback"
expect_content "$APP/publish.failed/HomeBot.dll" bad-old "unvalidated live moved aside, not promoted"
check "no recovery restart after the failed start" test "$(count "$LOG" start)" -eq 1
check "unit left inactive" test "$(cat "$STATE")" = inactive

# --- 9: unknown/empty service state fails closed before snapshot/swap ------
for bad_state in garbage ""; do
  new_env "state-${bad_state:-empty}"
  seed_active_build good0; seed_db; printf '%s' "$bad_state" >"$STATE"
  run_update; expect_status $? 1
  expect_content "$APP/publish/HomeBot.dll" good0 "live build unchanged ($bad_state)"
  check "no snapshot for state '${bad_state:-empty}'" test "$(snapshot_mains)" -eq 0
  expect_no_grep "$LOG" stop "no stop attempted for state '${bad_state:-empty}'"
  expect_no_grep "$LOG" start "no start attempted for state '${bad_state:-empty}'"
  expect_grep "$OUT" "unsupported or unknown state" "state rejected: '${bad_state:-empty}'"
done

# --- 10: failed stop is reported and does not snapshot/swap ----------------
new_env stop-fail
seed_active_build good0; seed_db; echo active >"$STATE"
export FAIL_STOP=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "live build unchanged after stop failure"
check "service still active" test "$(cat "$STATE")" = active
check "no snapshot after stop failure" test "$(snapshot_mains)" -eq 0
expect_no_grep "$LOG" start "no restart after stop failure"
expect_grep "$OUT" "could not stop homebot.service" "stop failure reported"
expect_grep "$OUT" "aborted before stopping" "no false stopped claim"

# --- 11: unhealthy active build is not used as rollback by fallback --------
new_env unhealthy-wrong-tree
seed_active_build current-unvalidated; seed_db; echo active >"$STATE"
mkdir -p "$APP/publish.old"; printf 'older-marked' >"$APP/publish.old/HomeBot.dll"
touch "$APP/publish.old/$MARKER"
export FAIL_HEALTH=1 FAIL_SWAP=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" older-marked "fallback restored older tree"
expect_content "$APP/publish.failed/HomeBot.dll" current-unvalidated "pre-update live preserved"
check "no restart of a fallback tree" test "$(count "$LOG" start)" -eq 0
expect_grep "$OUT" "no validated pre-update build was restored" "wrong-tree restart refused"

# --- 12: marker failure before stop aborts before touching the service -----
new_env touch-pre
seed_active_build good0; seed_db; echo active >"$STATE"
export FAIL_MARKER_TOUCH=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "live build unchanged after marker failure"
expect_no_file "$APP/publish/$MARKER" "unvalidated build still unmarked"
check "service left running" test "$(cat "$STATE")" = active
expect_no_grep "$LOG" stop "service never stopped"
check "no snapshot before stop" test "$(snapshot_mains)" -eq 0
expect_grep "$OUT" "could not mark" "pre-stop marker failure reported"

# --- 13: post-health marker failure exits nonzero but leaves healthy build -
new_env touch-post
seed_active_build good0; seed_db; echo active >"$STATE"
touch "$APP/publish/$MARKER"
export FAIL_MARKER_TOUCH=1 PUBLISH_CONTENT=healthy-new
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" healthy-new "healthy new build still deployed"
expect_no_file "$APP/publish/$MARKER" "new build left unmarked"
check "healthy build left running" test "$(cat "$STATE")" = active
check "started exactly once" test "$(count "$LOG" start)" -eq 1
check "never stopped after health" test "$(count "$LOG" stop)" -eq 1
expect_grep "$OUT" "healthy but could not be marked" "post-health marker failure reported"

# --- 14: missing curl refuses to mutate the deployment ---------------------
new_env no-curl
seed_active_build good0; seed_db; echo active >"$STATE"
run_update_no_curl; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "live build unchanged without curl"
check "no snapshot without curl" test "$(snapshot_mains)" -eq 0
expect_no_grep "$LOG" stop "no stop without curl"
expect_no_grep "$LOG" start "no start without curl"
expect_grep "$OUT" "curl is required" "missing curl reported"

# --- 15: concurrent invocation is refused by the lock ----------------------
new_env lock-fail
seed_active_build good0; seed_db; echo active >"$STATE"
export FAIL_LOCK=1
run_update; expect_status $? 1
expect_content "$APP/publish/HomeBot.dll" good0 "live build unchanged when locked"
check "no snapshot when locked" test "$(snapshot_mains)" -eq 0
expect_no_grep "$LOG" stop "no stop when locked"
expect_no_grep "$LOG" start "no start when locked"
expect_grep "$OUT" "another update is already running" "lock contention reported"

# Settings come from .env unless overridden in the updater environment.
for source in dotenv exported; do
  new_env "settings-$source"
  seed_inactive_build old; seed_db
  aged="$ROOT/backups/preupdate-homebot.db.2025-01-01-1200"
  touch -d '5 days ago' "$aged"
  cat >>"$APP/.env" <<'EOF'
HOMEBOT_BACKUP_KEEP_DAYS=1
HOMEBOT_HEALTH_URL=http://fixture.invalid/dotenv
HOMEBOT_HEALTH_TIMEOUT_SECONDS=08
EOF
  if [[ "$source" == exported ]]; then
    export HOMEBOT_BACKUP_KEEP_DAYS=0 HOMEBOT_HEALTH_URL=http://fixture.invalid/exported HOMEBOT_HEALTH_TIMEOUT_SECONDS=4
  fi
  run_update; expect_status $? 0
  expect_grep "$LOG" "http://fixture.invalid/$source" "$source readiness URL"
  if [[ "$source" == dotenv ]]; then
    expect_no_file "$aged" ".env retention prunes old snapshot"
    expect_grep "$OUT" "up to 8s" ".env timeout parsed as decimal"
  else
    expect_file "$aged" "exported retention zero overrides .env"
    expect_grep "$OUT" "up to 4s" "exported timeout overrides .env"
  fi
done

new_env redirect
seed_inactive_build old; seed_db
export HEALTH_CODE=302 HOMEBOT_HEALTH_TIMEOUT_SECONDS=1
run_update; expect_status $? 1
check "curl limited to remaining deadline" grep -Eq '^probe (0\.[0-9]{2}|1\.00) ' "$LOG"
expect_grep "$OUT" "within 1s" "configured deadline reported"
expect_no_file "$APP/publish/$MARKER" "redirect not considered ready"
check "unit stopped after redirect" test "$(cat "$STATE")" = inactive

new_env invalid-timeout
seed_active_build old; seed_db; echo active >"$STATE"
export HOMEBOT_HEALTH_TIMEOUT_SECONDS=0
run_update; expect_status $? 1
expect_grep "$OUT" "must be a positive integer" "invalid timeout rejected"
expect_no_grep "$LOG" stop "invalid timeout leaves service running"

new_env unchanged-pull
seed_inactive_build old
run_update; expect_status $? 0
expect_no_grep "$OUT" "Updater changed" "unchanged pull did not announce re-exec"
check "unchanged pull ran once" test "$(count "$LOG" pull)" -eq 1
check "unchanged pull staged once" test "$(count "$LOG" publish)" -eq 1
check "unchanged pull staged in the original invocation" grep -Fxq -- 'publish guard=' "$LOG"

for pull in fail remove-common; do
  new_env "pull-$pull"
  seed_active_build old; echo active >"$STATE"
  export PULL_CHANGES="$pull"
  run_update; expect_status $? 1
  check "git pull attempted ($pull)" test "$(count "$LOG" pull)" -eq 1
  expect_no_grep "$LOG" publish "no publish after $pull"
  expect_no_grep "$LOG" stop "no stop after $pull"
  expect_content "$STATE" active "service left active after $pull"
  expect_content "$APP/publish/HomeBot.dll" old "live build unchanged after $pull"
  expect_grep "$OUT" "Update aborted before stopping" "exit trap reported $pull"
  if [[ "$pull" == remove-common ]]; then
    expect_grep "$OUT" "upstream removed $APP/scripts/ubuntu/_common.sh; aborting before stopping the service" "missing pulled script identified"
  fi
done

new_env missing-inherited-lock
seed_active_build old; echo active >"$STATE"
export HOMEBOT_UPDATER_REEXEC=1
run_update; expect_status $? 1
expect_grep "$OUT" "lost update lock across re-exec" "missing inherited lock identified"
expect_no_grep "$LOG" flock "did not try to reacquire the missing lock"
expect_no_grep "$LOG" stop "lost lock leaves service running"

# A fake pull changes either checked-out script. The real exec must load that
# change, keep argv intact and not pull or stage twice.
for changed in updater common; do
  new_env "reexec-$changed & 'quoted'"
  seed_inactive_build old
  export PULL_CHANGES="$changed"
  run_update 'one argument; $literal' ''; expect_status $? 0
  expect_grep "$OUT" 'pulled copy: guard=1, argc=2, arg1=<one argument; $literal>, arg2=<>' "$changed change loaded after exec"
  check "pulled copy ran once" test "$(count "$OUT" 'pulled copy:')" -eq 1
  check "pulled only once" test "$(count "$LOG" pull)" -eq 1
  check "staged only once" test "$(count "$LOG" publish)" -eq 1
done

new_env "quoted root [\$] & % it's"
seed_active_build old; seed_db; echo active >"$STATE"
db="$APP/home bot's [\$].db"
mv -- "$APP/homebot.db" "$db"
mv -- "$APP/homebot.db-wal" "$db-wal"
printf 'HOMEBOT_DATABASE_PATH=%s\n' "$db" >>"$APP/.env"
run_update; expect_status $? 0
expect_content "$APP/publish/HomeBot.dll" new-build "published in literal app path"
expect_file "$APP/publish.old/$MARKER" "rollback marker in literal app path"
expect_content "$ROOT/backups/preupdate-${db##*/}.2026-01-01-1200" LIVE-DB "literal backup directory and database basename"
expect_content "$ROOT/backups/preupdate-${db##*/}.2026-01-01-1200-wal" LIVE-WAL "literal backup sidecar"
export FAIL_START=1
run_update; expect_status $? 1
printf -v retry_arg '%q' "$APP/scripts/ubuntu/update-homebot.sh"
expect_grep "$OUT" "sudo bash $retry_arg" "recovery command quotes the literal app path"
printf -v inspect_line '  ls -la -- %q %q %q 2>/dev/null' "$APP/publish" "$APP/publish.old" "$APP/publish.failed"
check "inspection paths and redirect have separate shell tokens" grep -Fxq -- "$inspect_line" "$OUT"

# Scalar directives are unquoted and literal; only specifiers are doubled.
# ExecStart is argv-tokenized and must be quoted/escaped.
template="${SCRIPT%/*}/../systemd/homebot.service.example"
want_wd="$(grep -m1 '^WorkingDirectory=' "$template")"
want_ef="$(grep -m1 '^EnvironmentFile=' "$template")"
check "hand-written unit declares WorkingDirectory" test -n "$want_wd"
check "hand-written unit declares EnvironmentFile" test -n "$want_ef"
(
  source "${SCRIPT%/*}/_common.sh"
  render_systemd_unit /opt/homebot/app /usr/bin/dotnet "$template"
) >"$OUT"
expect_status $? 0
check "default WorkingDirectory matches hand-written unit" \
  test "$(grep -m1 '^WorkingDirectory=' "$OUT")" = "$want_wd"
check "default EnvironmentFile matches hand-written unit" \
  test "$(grep -m1 '^EnvironmentFile=' "$OUT")" = "$want_ef"

unit_src="$template"
for template in "$unit_src" "$WORK/no-template"; do
  (
    source "${SCRIPT%/*}/_common.sh"
    render_systemd_unit '/opt/home bot % app' /usr/bin/dotnet "$template"
  ) >"$OUT"
  expect_status $? 0
  check "space+% working directory is an unquoted literal with %% only" \
    grep -Fxq -- 'WorkingDirectory=/opt/home bot %% app' "$OUT"
  check "space+% environment file is an unquoted literal with %%" \
    grep -Fxq -- 'EnvironmentFile=/opt/home bot %% app/.env' "$OUT"
  check "space+% ExecStart arguments are quoted" \
    grep -Fxq -- 'ExecStart=:"/usr/bin/dotnet" "/opt/home bot %% app/publish/HomeBot.dll"' "$OUT"

  (
    source "${SCRIPT%/*}/_common.sh"
    render_systemd_unit '/opt/a & [x]* % $d "q" \' '/usr/bin/do"net %' "$template"
  ) >"$OUT"
  expect_status $? 0
  check "special working directory keeps literal quotes/backslash" \
    grep -Fxq -- 'WorkingDirectory=/opt/a & [x]* %% $d "q" \/.' "$OUT"
  check "special environment file keeps literal quotes/backslash and %%" \
    grep -Fxq -- 'EnvironmentFile=/opt/a & [x]* %% $d "q" \/./.env' "$OUT"
  check "special ExecStart escapes quotes and backslashes" \
    grep -Fxq -- 'ExecStart=:"/usr/bin/do\"net %%" "/opt/a & [x]* %% $d \"q\" \\/./publish/HomeBot.dll"' "$OUT"

  (
    source "${SCRIPT%/*}/_common.sh"
    render_systemd_unit '/opt/home bot ' /usr/bin/dotnet "$template"
  ) >"$OUT"
  expect_status $? 0
  check "trailing-blank working directory keeps its final component" \
    grep -Fxq -- 'WorkingDirectory=/opt/home bot /.' "$OUT"
  check "trailing-blank environment file keeps its final component" \
    grep -Fxq -- 'EnvironmentFile=/opt/home bot /./.env' "$OUT"
done

for failure in find rm; do
  new_env "prune-$failure"
  seed_active_build old; seed_db; echo active >"$STATE"
  aged="$ROOT/backups/preupdate-homebot.db.2020-01-01-1200"
  touch -t 202001011200 "$aged"
  export PRUNE_FAIL="$failure"
  run_update; expect_status $? 0
  expect_grep "$OUT" 'could not prune pre-update snapshots' "$failure failure warned"
  expect_file "$aged" "old snapshot still available"
  expect_content "$ROOT/backups/preupdate-homebot.db.2026-01-01-1200" LIVE-DB "new snapshot still available"
  expect_file "$APP/publish/$MARKER" "new build passed health despite prune failure"
  expect_content "$STATE" active "service remains active"
done

if [[ "$fail" -ne 0 ]]; then echo "RESULT: FAIL" >&2; exit 1; fi
echo "RESULT: PASS"
