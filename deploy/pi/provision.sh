#!/usr/bin/env bash
# One-time setup of a fresh Raspberry Pi OS Lite (64-bit) install as the Hearth panel.
# Run on the Pi as the login user:   bash provision.sh
# Safe to run again. Not yet run on a Pi; read it before you run it.
set -euo pipefail

echo "== Packages"
sudo apt-get update
sudo apt-get install -y cage chromium seatd ddcutil ca-certificates curl

if ! command -v docker >/dev/null; then
  echo "== Docker"
  curl -fsSL https://get.docker.com | sudo sh
fi
sudo usermod -aG docker "$USER"

echo "== Kiosk user"
if ! id kiosk >/dev/null 2>&1; then
  sudo useradd --create-home --shell /usr/sbin/nologin kiosk
fi
sudo usermod -aG video,input,render kiosk

echo "== App directory"
sudo mkdir -p /opt/hearth
sudo chown "$USER":"$USER" /opt/hearth
# Writable by the container's app user (uid 1654): Spotify keeps its replacement refresh token here.
sudo install -d -m 700 -o 1654 -g 1654 /opt/hearth/data
if [ ! -f /opt/hearth/.env ]; then
  sudo install -m 600 -o root -g root /dev/null /opt/hearth/.env
  echo "Created an empty /opt/hearth/.env; fill it in from deploy/.env.example."
fi

echo "== Kiosk service"
sudo install -m 644 "$(dirname "$0")/hearth-kiosk.service" /etc/systemd/system/hearth-kiosk.service
# The deploy script restarts the kiosk; allow just that without a password.
echo "$USER ALL=(root) NOPASSWD: /usr/bin/systemctl restart hearth-kiosk" | sudo tee /etc/sudoers.d/hearth-kiosk >/dev/null
sudo chmod 440 /etc/sudoers.d/hearth-kiosk
sudo systemctl daemon-reload
sudo systemctl enable hearth-kiosk
sudo systemctl set-default graphical.target

echo "== Watchdog and updates"
sudo mkdir -p /etc/systemd/system.conf.d
printf '[Manager]\nRuntimeWatchdogSec=15s\n' | sudo tee /etc/systemd/system.conf.d/watchdog.conf >/dev/null
sudo apt-get install -y unattended-upgrades

echo
echo "Done. Log out and back in (for the docker group), deploy from the PC, then reboot."
