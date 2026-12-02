#!/usr/bin/env bash
# One-time setup of a Raspberry Pi OS (64-bit, Bookworm) install as the Hearth panel. Works on the
# Lite edition and on the desktop edition; on the desktop edition it turns off the desktop login
# (LightDM) so the kiosk owns the screen from the next boot. The desktop stays installed. To get
# it back:   sudo systemctl disable hearth-kiosk && sudo systemctl enable lightdm && sudo reboot
#
# Run on the Pi as the login user:   bash provision.sh
# Safe to run again. Changes take effect at the next reboot.
set -euo pipefail

echo "== Packages"
sudo apt-get update
sudo apt-get install -y cage chromium seatd ddcutil ca-certificates curl unattended-upgrades fonts-noto-color-emoji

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
  # docker compose reads this as the login user, so that user owns it; nobody else can read it.
  install -m 600 /dev/null /opt/hearth/.env
  echo "Created an empty /opt/hearth/.env; fill it in from deploy/.env.example."
fi

echo "== Kiosk service"
sudo install -m 644 "$(dirname "$0")/hearth-kiosk.service" /etc/systemd/system/hearth-kiosk.service
# The deploy script restarts the kiosk; allow just that without a password.
echo "$USER ALL=(root) NOPASSWD: /usr/bin/systemctl restart hearth-kiosk" | sudo tee /etc/sudoers.d/hearth-kiosk >/dev/null
sudo chmod 440 /etc/sudoers.d/hearth-kiosk
# A desktop login (LightDM on the desktop edition) would fight the kiosk for the screen.
if [ -L /etc/systemd/system/display-manager.service ]; then
  manager="$(basename "$(readlink -f /etc/systemd/system/display-manager.service)" .service)"
  sudo systemctl disable "$manager"
  echo "Turned off the desktop login ($manager) from the next boot."
fi
sudo systemctl daemon-reload
sudo systemctl enable hearth-kiosk
sudo systemctl set-default graphical.target

echo "== Watchdog"
# systemd pets the Pi's hardware watchdog; if the system hangs for 15 s, the Pi reboots.
sudo mkdir -p /etc/systemd/system.conf.d
printf '[Manager]\nRuntimeWatchdogSec=15s\n' | sudo tee /etc/systemd/system.conf.d/watchdog.conf >/dev/null

echo
echo "Done. Deploy from the PC (deploy/deploy.ps1), then reboot the Pi to start the kiosk."
