#!/usr/bin/env bash
set -euo pipefail
[[ ${GITHUB_ACTIONS:-} == true && ${RUNNER_ENVIRONMENT:-} == github-hosted ]] || { echo 'This test only runs on GitHub-hosted runners.' >&2; exit 1; }
mkdir -p startup-logs
home=$(mktemp -d)
label=com.swigerb.buildpane
domain="gui/$(id -u)"
plist="$HOME/Library/LaunchAgents/$label.plist"
saved="$home/$label.plist"
export BUILDPANE_HOME="$home"
binary="$PWD/publish/buildpane"
cleanup() {
  "$binary" startup disable >/dev/null 2>&1 || true
  launchctl bootout "$domain/$label" >/dev/null 2>&1 || true
  rm -rf "$home"
}
trap cleanup EXIT
wait_for() {
  local condition=$1; shift
  local deadline=$((SECONDS + 120))
  while ((SECONDS < deadline)); do
    if "$@" > startup-logs/condition.log 2>&1; then return 0; fi
    sleep 2
  done
  echo "Timed out: $condition" >&2
  cat startup-logs/condition.log >&2 || true
  "$binary" status --json >&2 || true
  launchctl print "$domain/$label" >&2 || true
  return 1
}
status() { "$binary" status --json | python3 -c 'import json,sys; data=json.load(sys.stdin); assert data["daemonRunning"] is True; print(data["snapshot"]["processId"])'; }
down() { "$binary" status --json | python3 -c 'import json,sys; assert json.load(sys.stdin)["daemonRunning"] is False'; }
pid() { status 2>/dev/null; }
running() { [[ $(pid) =~ ^[0-9]+$ ]]; }
changed() { local current; current=$(pid); [[ $current =~ ^[0-9]+$ && $current != "$1" ]]; }
stopped() { down; }
disabled() {
  local output
  output=$(launchctl print-disabled "$domain") || return 1
  if ! grep -F "\"$label\" => disabled" <<< "$output"; then
    echo "Launch agent is not disabled: $output" >&2
    return 1
  fi
}
[[ ! -e $plist ]] || { echo 'Unexpected pre-existing BuildPane startup registration.' >&2; exit 1; }
"$binary" startup enable --mode background
wait_for 'launchd initial start' running
first=$(pid)
echo "initial daemon PID $first"
kill -9 "$first"
wait_for 'launchd crash recovery' changed "$first"
second=$(pid)
echo "restarted daemon PID $second"
"$binary" stop --force
wait_for 'clean stop stays stopped' stopped
launchctl print "$domain/$label"
sleep 12
stopped
launchctl bootout "$domain/$label"
launchctl bootstrap "$domain" "$plist"
wait_for 'bootstrap simulates a new login' running
third=$(pid)
echo "bootstrap daemon PID $third"
cp "$plist" "$saved"
"$binary" startup disable
[[ ! -e $plist ]]
disabled
"$binary" stop --force || true
wait_for 'disabled daemon stops' down
launchctl bootout "$domain/$label" >/dev/null 2>&1 || true
if launchctl bootstrap "$domain" "$saved" > startup-logs/disabled-bootstrap.log 2>&1; then
  echo 'launchd accepted the saved disabled plist; checking that it does not run.'
  deadline=$((SECONDS + 15))
  while ((SECONDS < deadline)); do
    if running; then echo 'Disabled launch agent started from its saved plist.' >&2; exit 1; fi
    sleep 1
  done
else
  echo 'launchd refused to bootstrap the saved disabled plist; checking the disabled state independently.'
  cat startup-logs/disabled-bootstrap.log
  disabled
fi
down
launchctl bootout "$domain/$label" >/dev/null 2>&1 || true
launchctl disable "$domain/$label"
disabled
echo 'macOS launchd enable, crash, clean stop, bootstrap and disable checks passed.'
echo 'A true macOS login or reboot is not available on GitHub-hosted runners; bootstrap is the closest equivalent.'
