#!/usr/bin/env bash
# Removes RingHawk Server. Your data in /var/lib/ringhawk-server is kept unless you add --delete-data.
#   sudo ringhawk-server-uninstall  (or sudo ./uninstall.sh from the download)
#   sudo ./uninstall.sh                 remove the server, keep the data
#   sudo ./uninstall.sh --delete-data   remove the server and every account and synced record on it
set -euo pipefail
if [ "$(id -u)" -ne 0 ]; then echo "Run this with sudo: sudo ./uninstall.sh"; exit 1; fi
purge=false
[ "${1:-}" = "--delete-data" ] && purge=true
systemctl disable --now ringhawk-server 2>/dev/null || true
rm -f /etc/systemd/system/ringhawk-server.service
systemctl daemon-reload
rm -rf /opt/ringhawk-server
rm -f /usr/local/sbin/ringhawk-server-uninstall
if $purge; then
  rm -rf /var/lib/ringhawk-server
  userdel ringhawk 2>/dev/null || true
  echo "RingHawk Server and its data were removed."
else
  echo "RingHawk Server removed. Data kept in /var/lib/ringhawk-server (run with --delete-data to remove it too)."
fi
