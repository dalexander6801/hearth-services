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
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y cage chromium seatd ddcutil ca-certificates curl gnupg unattended-upgrades fonts-noto-color-emoji

echo "== Security updates"
# Install Debian security fixes every day without asking (Debian's default origins), plus Raspberry
# Pi's own repository, which is where this OS gets Chromium, the kernel and the firmware. Docker is
# left out on purpose: an upgrade restarts the daemon and the panel with it. Nothing reboots by itself.
printf 'APT::Periodic::Update-Package-Lists "1";\nAPT::Periodic::Unattended-Upgrade "1";\n' |
  sudo tee /etc/apt/apt.conf.d/20auto-upgrades >/dev/null
sudo tee /etc/apt/apt.conf.d/51hearth-unattended-upgrades >/dev/null <<'EOF'
Unattended-Upgrade::Origins-Pattern {
  "origin=Raspberry Pi Foundation,codename=${distro_codename}";
};
EOF
sudo systemctl enable --now unattended-upgrades apt-daily.timer apt-daily-upgrade.timer

if ! command -v docker >/dev/null; then
  echo "== Docker"
  # From Docker's own apt repository, so every package is signature-checked by apt and the Docker
  # updates arrive with apt upgrade. (Debian's bookworm packages have Compose v1, which lacks the
  # `docker compose` command and the compose-file features deploy/ uses.) The repository key is
  # checked against the fingerprint Docker publishes before apt is told to trust it.
  docker_key_fingerprint=9DC858229FC7DD38854AE2D88D81803C0EBFCD88
  key_file="$(mktemp)"
  curl -fsSL https://download.docker.com/linux/debian/gpg -o "$key_file"
  actual="$(gpg --show-keys --with-colons "$key_file" | awk -F: '$1 == "fpr" && !seen { print $10; seen = 1 }' || true)"
  if [ "$actual" != "$docker_key_fingerprint" ]; then
    echo "Docker's repository key has fingerprint '$actual', not $docker_key_fingerprint; stopping." >&2
    rm -f "$key_file"
    exit 1
  fi
  sudo install -m 0755 -d /etc/apt/keyrings
  sudo install -m 0644 "$key_file" /etc/apt/keyrings/docker.asc
  rm -f "$key_file"
  # Raspberry Pi OS 64-bit is Debian on arm64, so Docker's Debian repository is the right one.
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian $(. /etc/os-release && echo "$VERSION_CODENAME") stable" |
    sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
  sudo apt-get update
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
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
