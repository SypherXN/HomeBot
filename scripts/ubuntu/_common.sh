# Shared helpers for install-homebot.sh and update-homebot.sh
# shellcheck shell=bash

# Written into a publish tree only after the service starts and passes readiness.
# A tree without it is never used as an automatic rollback target.
HOMEBOT_KNOWN_GOOD_MARKER=".homebot-known-good"

read_env_var() {
  local file="$1" key="$2"
  [[ -f "$file" ]] || return 1
  local line
  line="$(grep -E "^${key}=" "$file" 2>/dev/null | tail -1 || true)"
  [[ -n "$line" ]] || return 1
  printf '%s' "${line#*=}" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//' | tr -d '\r'
}

# Returns 0 when .env has the minimum values for a working Discord + API deployment.
env_file_ready() {
  local file="$1"
  local token guild api_on api_tok jwt

  token="$(read_env_var "$file" DISCORD_TOKEN || true)"
  guild="$(read_env_var "$file" DISCORD_GUILD_ID || true)"
  api_on="$(read_env_var "$file" HOMEBOT_API_ENABLED || true)"
  api_tok="$(read_env_var "$file" HOMEBOT_API_TOKEN || true)"
  jwt="$(read_env_var "$file" HOMEBOT_WEB_JWT_SECRET || true)"

  [[ -n "$token" ]] || return 1
  [[ -n "$guild" ]] || return 1
  [[ "${api_on,,}" == "true" ]] || return 1
  [[ -n "$api_tok" ]] || return 1
  [[ ${#jwt} -ge 32 ]] || return 1
  return 0
}

print_env_reminder() {
  local env_path="$1" service="$2"
  echo ""
  echo "==> Configure secrets before HomeBot can run:"
  printf '    sudo -u homebot nano -- %q\n' "$env_path"
  echo ""
  echo "    Required minimum (no quotes around values):"
  echo "      DISCORD_TOKEN=..."
  echo "      DISCORD_GUILD_ID=...          # digits only"
  echo "      HOMEBOT_API_ENABLED=true"
  echo "      HOMEBOT_API_TOKEN=...         # long random secret"
  echo "      HOMEBOT_WEB_JWT_SECRET=...    # at least 32 characters"
  echo ""
  echo "    Use KEY=value lines only — no 'export'. Avoid inline # comments on the same line."
  printf '    Then: sudo systemctl restart %q\n' "$service"
  echo "    Check: curl -sS http://127.0.0.1:5050/api/health"
  echo ""
}

install_systemd_unit() {
  local app_dir="$1"
  local service_name="$2"
  local unit_dest="/etc/systemd/system/${service_name}"
  local script_dir unit_src dotnet_bin unit

  script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
  unit_src="${script_dir}/../systemd/homebot.service.example"
  dotnet_bin="$(command -v dotnet)"

  if [[ -z "$dotnet_bin" ]]; then
    echo "dotnet not found in PATH" >&2
    return 1
  fi

  unit="$(render_systemd_unit "$app_dir" "$dotnet_bin" "$unit_src")" || return 1
  printf '%s\n' "$unit" >"$unit_dest" &&
    systemctl daemon-reload
}

render_systemd_unit() {
  local app_dir="$1" dotnet_bin="$2" unit_src="$3"
  local working_dir env_path dll line

  if [[ "$app_dir$dotnet_bin" == *[$'\r\n']* ]]; then
    echo "Systemd unit paths cannot contain line breaks." >&2
    return 1
  fi
  # WorkingDirectory= and EnvironmentFile= are scalars, not argv: the rest of the
  # line is the value, so spaces and quotes are literal and need no quoting. All
  # three directives expand specifiers, so every literal % becomes %%.
  if [[ "$app_dir" == *[[:blank:]] || "$app_dir" == *\\ ]]; then app_dir+="/."; fi
  working_dir="${app_dir//%/%%}"
  env_path="${working_dir}/.env"
  dll="${working_dir}/publish/HomeBot.dll"
  # ExecStart is argv-tokenized; its : prefix disables $ expansion. Quote and
  # escape the two arguments there, unlike the scalar directives above.
  dotnet_bin="${dotnet_bin//%/%%}"
  dotnet_bin="${dotnet_bin//\\/\\\\}"
  dotnet_bin="${dotnet_bin//\"/\\\"}"
  dll="${dll//\\/\\\\}"
  dll="${dll//\"/\\\"}"

  if [[ -f "$unit_src" ]]; then
    cat -- "$unit_src"
  else
    cat <<'EOF'
[Unit]
Description=HomeBot Discord + API
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=homebot
Group=homebot
WorkingDirectory=/opt/homebot/app
EnvironmentFile=/opt/homebot/app/.env
ExecStart=/usr/bin/dotnet /opt/homebot/app/publish/HomeBot.dll
Restart=on-failure
RestartSec=10

[Install]
WantedBy=multi-user.target
EOF
  fi | while IFS= read -r line || [[ -n "$line" ]]; do
    case "$line" in
      WorkingDirectory=*) printf 'WorkingDirectory=%s\n' "$working_dir" ;;
      EnvironmentFile=*) printf 'EnvironmentFile=%s\n' "$env_path" ;;
      ExecStart=*) printf 'ExecStart=:"%s" "%s"\n' "$dotnet_bin" "$dll" ;;
      *) printf '%s\n' "$line" ;;
    esac
  done
}

stage_homebot() {
  local app_dir="$1"
  local live="${app_dir}/publish" staging="${app_dir}/publish.new"

  # Build into a staging tree. If dotnet publish fails midway, the directory systemd
  # runs ("${live}") is untouched, so the live service (or restart trap) keeps the old build.
  rm -rf -- "${staging}"
  if ! sudo -u homebot bash -c 'cd -- "$1" && exec dotnet publish -c Release -o "$2"' \
      bash "${app_dir}" "${staging}"; then
    echo "Publish failed; ${live} left unchanged." >&2
    return 1
  fi
  if [[ ! -f "${staging}/HomeBot.dll" ]]; then
    echo "Publish produced no ${staging}/HomeBot.dll; ${live} left unchanged." >&2
    return 1
  fi
}

activate_staged_homebot() {
  local app_dir="$1"
  local live="${app_dir}/publish" staging="${app_dir}/publish.new"
  local previous="${app_dir}/publish.old" failed="${app_dir}/publish.failed"
  local live_known=0 prev_known=0

  # Self-heal an interrupted swap: a kill between "mv live previous" and "mv staging live"
  # leaves no ${live}, so the service has nothing to execute. Put the old build back first.
  # On a fresh install neither directory exists, so this is a no-op.
  if [[ ! -d "${live}" && -d "${previous}" ]]; then
    if [[ -f "${previous}/${HOMEBOT_KNOWN_GOOD_MARKER}" ]]; then
      echo "Found ${previous} but no ${live} (interrupted update); restoring the known-good build." >&2
    else
      echo "Found ${previous} but no ${live} (interrupted update); restoring it (not marked known-good)." >&2
    fi
    if ! mv "${previous}" "${live}"; then
      echo "Could not restore ${previous} to ${live}." >&2
      return 1
    fi
  fi

  if [[ ! -f "${staging}/HomeBot.dll" ]]; then
    echo "No staged build at ${staging}/HomeBot.dll; ${live} left unchanged." >&2
    return 1
  fi

  if [[ -f "${live}/${HOMEBOT_KNOWN_GOOD_MARKER}" ]]; then live_known=1; fi
  if [[ -f "${previous}/${HOMEBOT_KNOWN_GOOD_MARKER}" ]]; then prev_known=1; fi

  # Never delete a known-good tree before the new build is validated, and never promote
  # an unvalidated tree (a failed start, or an interrupted previous swap) as the rollback
  # target. Trees that cannot be rollback targets are moved aside for inspection instead.
  if [[ "${prev_known}" -eq 1 && "${live_known}" -eq 1 ]]; then
    # live is the newer validated build, so it becomes the rollback target.
    rm -rf "${failed}"
    if ! mv "${previous}" "${failed}"; then
      echo "Could not move the older known-good ${previous} aside; ${live} left unchanged." >&2
      return 1
    fi
    if ! mv "${live}" "${previous}"; then
      mv "${failed}" "${previous}" || true
      echo "Could not move ${live} to ${previous}; ${live} left unchanged." >&2
      return 1
    fi
  elif [[ "${prev_known}" -eq 1 ]]; then
    # previous is the last known-good build; keep it untouched. live is unvalidated
    # (the failed build a retry is replacing), so preserve it only for inspection.
    if [[ -d "${live}" ]]; then
      rm -rf "${failed}"
      if ! mv "${live}" "${failed}"; then
        echo "Could not move unvalidated ${live} to ${failed}; ${live} left unchanged." >&2
        return 1
      fi
    fi
  elif [[ "${live_known}" -eq 1 ]]; then
    # live was the running (validated) build; it becomes the rollback target.
    # Any unmarked previous tree is kept for inspection, not promoted.
    if [[ -d "${previous}" ]]; then
      rm -rf "${failed}"
      if ! mv "${previous}" "${failed}"; then
        echo "Could not move ${previous} to ${failed}; ${live} left unchanged." >&2
        return 1
      fi
    fi
    if [[ -d "${live}" ]] && ! mv "${live}" "${previous}"; then
      echo "Could not move ${live} to ${previous}; ${live} left unchanged." >&2
      return 1
    fi
  else
    # No tree is marked known-good (first run after install, or state left by an older
    # updater). Never promote an unvalidated live tree; keep an existing previous tree
    # as the safer rollback candidate and move live aside for inspection.
    if [[ -d "${previous}" ]]; then
      if [[ -d "${live}" ]]; then
        rm -rf "${failed}"
        if ! mv "${live}" "${failed}"; then
          echo "Could not move unvalidated ${live} to ${failed}; ${live} left unchanged." >&2
          return 1
        fi
      fi
    elif [[ -d "${live}" ]] && ! mv "${live}" "${previous}"; then
      echo "Could not move ${live} to ${previous}; ${live} left unchanged." >&2
      return 1
    fi
  fi

  # Swap by rename (same filesystem, inside APP_DIR) so systemd never sees a partial tree.
  if ! mv "${staging}" "${live}"; then
    echo "Could not move ${staging} into ${live}; restoring the previous build." >&2
    if [[ ! -d "${live}" && -d "${previous}" ]]; then
      mv "${previous}" "${live}" || true
    fi
    return 1
  fi
}

publish_homebot() {
  local app_dir="$1"
  stage_homebot "${app_dir}" && activate_staged_homebot "${app_dir}"
}

# Git does not track the executable bit on these scripts; systemd units invoke them directly.
ensure_script_executables() {
  local app_dir="$1"
  find "${app_dir}/scripts" -type f -name '*.sh' -exec chmod +x {} \;
}
