#!/usr/bin/env bash
set -euo pipefail
[[ ${GITHUB_ACTIONS:-} == true && ${RUNNER_ENVIRONMENT:-} == github-hosted ]] || { echo 'This test only runs on GitHub-hosted runners.' >&2; exit 1; }
mkdir -p startup-logs
work=$(mktemp -d)
pid=
login_pid=
cleanup() {
  if [[ -f $work/console.log ]]; then cp "$work/console.log" startup-logs/console.log || true; fi
  if [[ -f $work/condition.log ]]; then cp "$work/condition.log" startup-logs/condition.log || true; fi
  if [[ -n $login_pid ]]; then kill "$login_pid" 2>/dev/null || true; wait "$login_pid" 2>/dev/null || true; fi
  if [[ -n $pid ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  rm -rf "$work"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
image=ubuntu-24.04-server-cloudimg-amd64.img
release=https://cloud-images.ubuntu.com/releases/24.04/release-20261213
checksum=ce8aacfc51dca2628edf87901336f21d0443bb9961d8523e727f33d76c2c77e2
curl -fL --retry 3 "$release/$image" -o "$work/$image"
echo "$checksum  $work/$image" | sha256sum -c -
qemu-img create -f qcow2 -F qcow2 -b "$work/$image" "$work/disk.qcow2" 12G
ssh-keygen -q -t ed25519 -N '' -f "$work/key"
public=$(cat "$work/key.pub")
cat > "$work/user-data" <<EOF
#cloud-config
users:
  - name: probe
    sudo: ALL=(ALL) NOPASSWD:ALL
    shell: /bin/bash
    ssh_authorized_keys: [$public]
  - name: bpuser
    shell: /bin/bash
    ssh_authorized_keys: [$public]
ssh_pwauth: false
disable_root: true
write_files:
  - path: /etc/sudoers.d/probe-buildpane
    permissions: '0440'
    content: |
      probe ALL=(ALL) NOPASSWD:ALL
runcmd:
  - [install, -d, -o, bpuser, -g, bpuser, -m, '0755', /opt/buildpane-home]
  - [touch, /var/lib/buildpane-ready]
EOF
printf 'instance-id: buildpane-startup\nlocal-hostname: buildpane-startup\n' > "$work/meta-data"
cloud-localds "$work/seed.img" "$work/user-data" "$work/meta-data"
qemu-system-x86_64 -machine q35,accel=kvm -cpu host -m 2048 -smp 2 -display none -serial file:"$work/console.log" \
  -netdev user,id=n,hostfwd=tcp:127.0.0.1:2222-:22 -device virtio-net-pci,netdev=n \
  -drive file="$work/disk.qcow2",if=virtio,format=qcow2 -drive file="$work/seed.img",if=virtio,format=raw \
  > startup-logs/qemu.log 2>&1 &
pid=$!
ssh_options=(-i "$work/key" -o IdentitiesOnly=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -o ConnectTimeout=3 -o ServerAliveInterval=2 -o ServerAliveCountMax=2 -o Port=2222)
guest() { timeout -k 3 15 ssh "${ssh_options[@]}" "$1@127.0.0.1" "$2"; }
wait_for() {
  local label=$1; shift
  local deadline=$((SECONDS + 300))
  echo "Waiting for $label..."
  while ((SECONDS < deadline)); do
    if "$@" > "$work/condition.log" 2>&1; then return 0; fi
    sleep 3
  done
  echo "Timed out: $label" >&2
  tail -30 "$work/condition.log" >&2 || true
  tail -40 "$work/console.log" >&2 || true
  return 1
}
ready() { guest probe 'test -f /var/lib/buildpane-ready'; }
wait_for cloud-init ready
timeout -k 3 60 scp "${ssh_options[@]}" publish/buildpane probe@127.0.0.1:/tmp/buildpane
guest probe 'sudo install -m 0755 /tmp/buildpane /opt/buildpane'
boot() { guest probe 'cat /proc/sys/kernel/random/boot_id'; }
rebooted() { local id; id=$(boot 2>/dev/null) || return 1; [[ -n $id && $id != "$1" ]]; }
running() { guest probe 'pgrep -u bpuser -f "^/opt/buildpane daemon$" >/dev/null; result=$?; if ((result > 1)); then exit 2; fi; exit "$result"'; }
down() {
  if running; then
    return 1
  else
    local result=$?
    if ((result != 1)); then echo "Could not check for a daemon (exit $result)." >&2; return 1; fi
  fi
}
manager() { guest probe 'sudo systemctl is-active "user@$(id -u bpuser).service"'; }
disabled_window() {
  local start_seconds=$1 window deadline
  window=$((start_seconds * 3))
  if ((window < 45)); then window=45; fi
  deadline=$((SECONDS + window))
  echo "Watching for disabled startup for $window seconds (enabled start: $start_seconds seconds)."
  while ((SECONDS < deadline)); do
    if running; then echo 'Disabled startup started a daemon.' >&2; return 1; else
      local result=$?
      if ((result != 1)); then echo "Could not check for a daemon (exit $result)." >&2; return 1; fi
    fi
    sleep 1
  done
  down
}
status() { guest bpuser 'BUILDPANE_HOME=/opt/buildpane-home /opt/buildpane status --json' | python3 -c 'import json,sys; assert json.load(sys.stdin)["daemonRunning"] is True'; }
disabled() { guest bpuser 'BUILDPANE_HOME=/opt/buildpane-home /opt/buildpane startup status --json' | python3 -c 'import json,sys; assert json.load(sys.stdin)["isEnabled"] is False'; }
initial=$(boot)
guest probe 'sudo loginctl disable-linger bpuser'
ssh "${ssh_options[@]}" bpuser@127.0.0.1 'sleep 300' > "$work/login.log" 2>&1 &
login_pid=$!
sleep 2
guest bpuser 'BUILDPANE_HOME=/opt/buildpane-home /opt/buildpane startup enable --mode background'
wait_for 'daemon after login' running
status
guest probe 'sudo loginctl terminate-user bpuser'
wait "$login_pid" 2>/dev/null || true
login_pid=
wait_for 'daemon stops after login without linger' down
ssh "${ssh_options[@]}" bpuser@127.0.0.1 'sleep 300' > "$work/login.log" 2>&1 &
login_pid=$!
wait_for 'daemon starts on a new login without linger' running
status
guest probe 'sudo loginctl terminate-user bpuser'
wait "$login_pid" 2>/dev/null || true
login_pid=
wait_for 'daemon stops after second login without linger' down
guest probe 'sudo loginctl enable-linger bpuser'
guest bpuser 'true'
guest bpuser 'BUILDPANE_HOME=/opt/buildpane-home /opt/buildpane startup status --json'
wait_for 'daemon after linger' running
status
guest probe 'sudo reboot' || true
wait_for 'reboot with changed boot ID' rebooted "$initial"
wait_for 'user manager after first reboot' manager
enabled_at=$SECONDS
wait_for 'daemon after reboot with linger' running
enabled_start=$((SECONDS - enabled_at))
echo "Enabled daemon started $enabled_start seconds after the user manager became active."
status
guest bpuser 'BUILDPANE_HOME=/opt/buildpane-home /opt/buildpane startup disable'
guest bpuser 'BUILDPANE_HOME=/opt/buildpane-home /opt/buildpane stop --force' || true
wait_for 'daemon stopped before final reboot' down
disabled
before=$(boot)
guest probe 'sudo reboot' || true
wait_for 'second reboot' rebooted "$before"
wait_for 'user manager after second reboot' manager
disabled_window "$enabled_start"
disabled
guest bpuser 'journalctl --user -u buildpane.service --no-pager -n 20' > startup-logs/service.log 2>&1 || true
echo 'Linux reboot, login, linger and disable checks passed.'
