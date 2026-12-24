#!/usr/bin/env bash
# Helper for the "deployer" skill: run the local server and call its API.
#
#   deployer.sh start                 start the development server in the background (http://localhost:5276)
#   deployer.sh stop | status
#   deployer.sh token [scopes]        create an access token (default scope: *) and save it for later calls
#   deployer.sh api METHOD PATH [BODY]  call the API; BODY is JSON, or @file. Prints the JSON answer.
#
# Settings come from .claude/deployer.env (not committed): DEPLOYER_URL and DEPLOYER_TOKEN.
# Environment variables of the same names win, so another server can be targeted for one call.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
# DEPLOYER_SERVER=odin uses .claude/deployer-odin.env instead: one settings file per server.
env_file="$root/.claude/deployer${DEPLOYER_SERVER:+-$DEPLOYER_SERVER}.env"
pid_file="$root/.claude/deployer-server.pid"
log_file="$root/.claude/deployer-server.log"
server_dir="$root/src/Deployer.Server"

saved_url="" saved_token=""
if [[ -f "$env_file" ]]; then
  saved_url="$(sed -n 's/^DEPLOYER_URL=//p' "$env_file" | tail -1)"
  saved_token="$(sed -n 's/^DEPLOYER_TOKEN=//p' "$env_file" | tail -1)"
fi
url="${DEPLOYER_URL:-${saved_url:-http://localhost:5276}}"
token="${DEPLOYER_TOKEN:-$saved_token}"

running() { [[ -f "$pid_file" ]] && kill -0 "$(cat "$pid_file")" 2>/dev/null; }

case "${1:-}" in
  start)
    if running; then echo "Already running (pid $(cat "$pid_file")) at $url"; exit 0; fi
    if curl -sS -o /dev/null http://localhost:5276/ 2>/dev/null; then
      echo "Something is already serving http://localhost:5276 and this script did not start it (probably the user's own" >&2
      echo "'dotnet run'). Use it as it is; do not stop it. If /api/me answers 404 it is an older build: ask the user to restart it." >&2
      exit 1
    fi
    (cd "$server_dir" && dotnet build -v quiet -nologo >/dev/null)
    # "cd || exit" and not "cd && … &": the latter backgrounds a wrapper shell, whose pid is then the one
    # saved (so "stop" leaves the server running) and which keeps the caller's output pipe open.
    (cd "$server_dir" || exit 1
     ASPNETCORE_ENVIRONMENT=Development nohup dotnet bin/Debug/net10.0/Deployer.Server.dll \
        --urls http://localhost:5276 >"$log_file" 2>&1 </dev/null & echo $! >"$pid_file")
    for _ in $(seq 1 40); do
      if curl -fsS -o /dev/null http://localhost:5276/ 2>/dev/null; then echo "Started at http://localhost:5276 (log: $log_file)"; exit 0; fi
      running || break
      sleep 0.5
    done
    echo "The server did not start. Last log lines:" >&2; tail -20 "$log_file" >&2; exit 1 ;;
  stop)
    if running; then kill "$(cat "$pid_file")"; echo "Stopped."; else echo "Not running."; fi
    rm -f "$pid_file" ;;
  status)
    if running; then echo "Running (pid $(cat "$pid_file")) at http://localhost:5276"; else echo "Not started by this script."; fi
    if curl -fsS -o /dev/null "$url/" 2>/dev/null; then echo "$url answers."; else echo "$url does not answer."; fi
    [[ -n "$token" ]] && echo "A token is saved." || echo "No token saved: run \"$0 token\" (after the first user exists) or put one in .claude/deployer.env." ;;
  token)
    scopes="${2:-*}"
    # Tokens act as a user. "claude-skill" is this skill's own account (an administrator; its password is
    # random and kept nowhere, so it can only be used through tokens). Creating it again fails harmlessly.
    run_cli() { (cd "$server_dir" && ASPNETCORE_ENVIRONMENT=Development dotnet run --no-launch-profile -v quiet -- "$@"); }
    run_cli user create --name claude-skill --display "Claude (deployer skill)" --password "$(openssl rand -hex 24)" >/dev/null 2>&1 || true
    secret="$(run_cli token create --user claude-skill --name "claude-skill $(date +%F)" --scopes "$scopes" | tail -1)"
    [[ "$secret" == dpl_* ]] || { echo "Token creation failed." >&2; exit 1; }
    touch "$env_file"; chmod 600 "$env_file"
    { grep -v '^DEPLOYER_TOKEN=' "$env_file" || true; echo "DEPLOYER_TOKEN=$secret"; } >"$env_file.tmp" && mv "$env_file.tmp" "$env_file"
    chmod 600 "$env_file"
    echo "Created a token with scopes '$scopes' and saved it to .claude/deployer.env" ;;
  api)
    method="${2:?METHOD}"; path="${3:?PATH}"; body="${4:-}"
    args=(-sS -X "$method" "$url/${path#/}" -H 'Accept: application/json' -w '\n%{http_code}')
    [[ -n "$token" ]] && args+=(-H "Authorization: Bearer $token")
    [[ -n "$body" ]] && args+=(-H 'Content-Type: application/json' --data-binary "$body")
    out="$(curl "${args[@]}")" || { echo "Could not reach $url. Is the server running? (deployer.sh start)" >&2; exit 7; }
    code="${out##*$'\n'}"; out="${out%$'\n'*}"
    [[ -n "$out" ]] && printf '%s\n' "$out"
    if [[ "$code" -ge 400 ]]; then echo "HTTP $code" >&2; exit 22; fi ;;
  *)
    sed -n '2,10p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac
