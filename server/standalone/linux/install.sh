#!/usr/bin/env bash
# Installs RingHawk Server as a systemd service:  sudo ./install.sh
# Program: /opt/ringhawk-server   Data: /var/lib/ringhawk-server   Port: 8590
set -euo pipefail
if [ "$(id -u)" -ne 0 ]; then echo "Run this with sudo: sudo ./install.sh"; exit 1; fi
here="$(cd "$(dirname "$0")" && pwd)"

id ringhawk >/dev/null 2>&1 || useradd --system --home /var/lib/ringhawk-server --shell /usr/sbin/nologin ringhawk
mkdir -p /opt/ringhawk-server /var/lib/ringhawk-server
systemctl stop ringhawk-server 2>/dev/null || true
cp -r "$here/RingHawkServer" "$here/wwwroot" /opt/ringhawk-server/
[ -f /opt/ringhawk-server/appsettings.json ] || cp "$here/appsettings.json" /opt/ringhawk-server/
chmod +x /opt/ringhawk-server/RingHawkServer
chown -R ringhawk:ringhawk /var/lib/ringhawk-server
cp "$here/ringhawk-server.service" /etc/systemd/system/
install -m 755 "$here/uninstall.sh" /usr/local/sbin/ringhawk-server-uninstall
systemctl daemon-reload
systemctl enable --now ringhawk-server

ip=$(hostname -I 2>/dev/null | awk '{print $1}')
echo
echo "RingHawk Server is running."
echo "  Web panel:  http://${ip:-localhost}:8590"
echo "  Status:     systemctl status ringhawk-server"
echo "  Logs:       journalctl -u ringhawk-server -f"
echo "  Uninstall:  sudo ringhawk-server-uninstall   (add --delete-data to remove the data too)"
echo "If a firewall is on, allow port 8590 (for example: sudo ufw allow 8590/tcp)."
