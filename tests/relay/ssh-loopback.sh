#!/usr/bin/env bash
# Shows this machine to itself through a real SSH server on a loopback port. For CI: it writes ~/.ssh/config.
# Usage: ssh-loopback.sh <path of the published buildpane>
set -euo pipefail
app=$(realpath "$1")
dir=$(mktemp -d /tmp/bp-ssh-XXXXXX)
mkdir "$dir/daemon" "$dir/viewer"

ssh-keygen -q -t ed25519 -N '' -f "$dir/host"
ssh-keygen -q -t ed25519 -N '' -f "$dir/user"
cp "$dir/user.pub" "$dir/authorized_keys"
echo "[127.0.0.1]:22022 $(cut -d' ' -f1,2 "$dir/host.pub")" > "$dir/known_hosts"
cat > "$dir/sshd_config" <<EOF
ListenAddress 127.0.0.1:22022
HostKey $dir/host
AuthorizedKeysFile $dir/authorized_keys
PidFile $dir/sshd.pid
PasswordAuthentication no
StrictModes no
UsePAM yes
SetEnv BUILDPANE_HOME=$dir/daemon
EOF
mkdir -p -m 700 ~/.ssh
cat >> ~/.ssh/config <<EOF
Host bp-loopback bp-stranger bp-closed
  HostName 127.0.0.1
  Port 22022
  IdentityFile $dir/user
  IdentitiesOnly yes
  UserKnownHostsFile $dir/known_hosts
Match originalhost bp-stranger
  HostKeyAlias stranger
Match originalhost bp-closed
  ProxyCommand false
EOF
chmod 600 ~/.ssh/config
sudo mkdir -p /run/sshd
sudo "$(command -v sshd || echo /usr/sbin/sshd)" -f "$dir/sshd_config"
trap 'sudo kill "$(cat "$dir/sshd.pid")" || true; BUILDPANE_HOME=$dir/daemon "$app" stop > /dev/null || true' EXIT

cat > "$dir/viewer/config.json" <<EOF
{ "machines": [
  { "name": "loopback", "ssh": "bp-loopback", "command": "$app" },
  { "name": "stranger", "ssh": "bp-stranger", "command": "$app" },
  { "name": "closed", "ssh": "bp-closed", "command": "$app" },
  { "name": "missing", "ssh": "bp-loopback", "command": "/nowhere/buildpane" } ] }
EOF

watch() { BUILDPANE_HOME=$dir/viewer timeout 60 "$app" watch --machine "$1" --no-tui; }
expect_failure() {
  local output
  if output=$(watch "$1" 2>&1); then echo "$1 did not fail: $output"; exit 1; fi
  grep -qF -- "$2" <<< "$output" || { echo "$1: expected '$2', got: $output"; exit 1; }
  echo "ok: $1: $2"
}

expect_failure loopback "No daemon is running there"
expect_failure stranger "Run 'ssh bp-stranger' once"
expect_failure closed "Could not connect to closed"
expect_failure missing "was not found there"

BUILDPANE_HOME=$dir/daemon "$app" start
watch loopback > "$dir/watch.log" 2>&1 &
viewer=$!
for _ in $(seq 100); do pgrep -f "$app relay" > /dev/null && break; sleep 0.1; done
pgrep -f "$app relay" > /dev/null || { echo "The relay did not start."; cat "$dir/watch.log"; exit 1; }
sleep 2
kill -0 $viewer || { echo "The viewer ended early."; cat "$dir/watch.log"; exit 1; }
BUILDPANE_HOME=$dir/daemon "$app" stop
wait $viewer || { echo "The viewer failed."; cat "$dir/watch.log"; exit 1; }
cat "$dir/watch.log"
for _ in $(seq 50); do pgrep -f "$app relay" > /dev/null || break; sleep 0.1; done
if pgrep -f "$app relay"; then echo "The relay is still running."; exit 1; fi
echo "ok: loopback connected and ended with its daemon"
