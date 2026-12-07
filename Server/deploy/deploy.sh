#!/usr/bin/env bash
# Builds the real-time server for Linux on this machine and installs it on the test VPS as a systemd service.
# The VPS only runs it (1 core, 2 GB): nothing is compiled there.
#   Server/deploy/deploy.sh [ssh-host]      default host: chumcatch (see ~/.ssh/config)
# Server options (lag emulation, origin, --crypto required…) go into /etc/chumcatch/realtime.env on the VPS as
# REALTIME_ARGS="…". The server key is made on the first start in /var/lib/chumcatch/identity.key and kept across deploys.
set -euo pipefail
HOST=${1:-chumcatch}
HERE="$(cd "$(dirname "$0")" && pwd)"
OUT="$HERE/../.publish/realtime"
rm -rf "$OUT"
dotnet publish "$HERE/../src/ChumCatch.Realtime/ChumCatch.Realtime.csproj" -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:InvariantGlobalization=true -p:DebugType=none -o "$OUT" -v q
tar -C "$OUT" -czf "$HERE/../.publish/realtime.tgz" .
scp -q "$HERE/../.publish/realtime.tgz" "$HERE/chumcatch-realtime.service" "$HOST:/tmp/"
ssh "$HOST" 'set -e
  id chumcatch >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin chumcatch
  mkdir -p /opt/chumcatch/realtime /etc/chumcatch
  [ -f /etc/chumcatch/realtime.env ] || echo "REALTIME_ARGS=" > /etc/chumcatch/realtime.env
  rm -rf /opt/chumcatch/realtime/*
  tar -C /opt/chumcatch/realtime -xzf /tmp/realtime.tgz
  chmod +x /opt/chumcatch/realtime/chumcatch-realtime
  mv /tmp/chumcatch-realtime.service /etc/systemd/system/
  rm -f /tmp/realtime.tgz
  systemctl daemon-reload
  systemctl enable --now chumcatch-realtime >/dev/null 2>&1
  systemctl restart chumcatch-realtime
  sleep 1
  systemctl --no-pager --lines=5 status chumcatch-realtime | head -12
  ss -ulpn | grep 9000 || true
  journalctl -u chumcatch-realtime --since "-10s" --no-pager -o cat | grep -E "encryption|public key" || true'
