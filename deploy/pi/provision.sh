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
# Home Assistant's configuration, including its Tuya and Ring sign-ins. Its container runs as root;
# nobody else on the Pi needs to read it.
sudo install -d -m 700 -o root -g root /opt/hearth/homeassistant
if [ ! -f /opt/hearth/.env ]; then
  # docker compose reads this as the login user, so that user owns it; nobody else can read it.
  install -m 600 /dev/null /opt/hearth/.env
  echo "Created an empty /opt/hearth/.env; fill it in from deploy/.env.example."
fi

echo "== Bluetooth"
# The API container runs as uid 1654 and talks to BlueZ over the host's system bus (see
# deploy/docker-compose.yml). BlueZ's bus policy lets any user call it, but the bus drops a
# connection from a uid that has no account, so that uid gets a real (locked, login-less) one here.
if ! getent group 1654 >/dev/null; then
  sudo groupadd --system --gid 1654 hearth-app
fi
if ! getent passwd 1654 >/dev/null; then
  sudo useradd --system --uid 1654 --gid 1654 --no-create-home --shell /usr/sbin/nologin hearth-app
fi
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y bluez bluez-alsa-utils libasound2-plugin-bluez libasound2
# Some images ship with the radio soft-blocked until it is first used.
sudo rfkill unblock bluetooth || true
# bluez-alsa carries the sound to the speaker. Source only: the panel sends audio to speakers and
# does not offer itself to phones as one. (Debian's /etc/default/bluez-alsa is not read by the unit.)
sudo mkdir -p /etc/systemd/system/bluealsa.service.d
printf '[Service]\nExecStart=\nExecStart=/usr/bin/bluealsa -p a2dp-source\n' |
  sudo tee /etc/systemd/system/bluealsa.service.d/hearth.conf >/dev/null
sudo systemctl daemon-reload
sudo systemctl restart bluealsa
# bluealsa-aplay plays what phones send to the Pi; with no sink profile there is nothing to play.
sudo systemctl disable --now bluealsa-aplay 2>/dev/null || true
# On the desktop edition, PipeWire's session manager (WirePlumber) would claim Bluetooth audio for
# the kiosk's session too. The panel uses bluez-alsa for that, so WirePlumber is told to leave
# Bluetooth alone; it still handles the screen's own sound. To undo: delete the file and reboot.
if [ -d /usr/share/wireplumber/bluetooth.lua.d ]; then
  sudo mkdir -p /etc/wireplumber/bluetooth.lua.d
  echo 'bluez_monitor.enabled = false' |
    sudo tee /etc/wireplumber/bluetooth.lua.d/51-hearth-no-bluez.lua >/dev/null
fi

echo "== Spotify speaker"
# go-librespot, pinned and checked against the SHA-256 GitHub lists for this release asset.
librespot_version=v0.10.7
librespot_sha256=1959a87033c5d8ff012e6f8acd1ca1994234104455d9796b688c8d2193e7f28b
if [ "$(cat /usr/local/lib/hearth/go-librespot.version 2>/dev/null || true)" != "$librespot_version" ]; then
  work="$(mktemp -d)"
  curl -fsSL -o "$work/go-librespot.tar.gz" \
    "https://github.com/devgianlu/go-librespot/releases/download/$librespot_version/go-librespot_linux_arm64.tar.gz"
  if ! echo "$librespot_sha256  $work/go-librespot.tar.gz" | sha256sum -c --quiet; then
    echo "go-librespot $librespot_version does not match its pinned checksum; stopping." >&2
    rm -rf "$work"
    exit 1
  fi
  tar -xzf "$work/go-librespot.tar.gz" -C "$work"
  sudo install -m 755 "$work/go-librespot" /usr/local/bin/go-librespot
  sudo install -d /usr/local/lib/hearth
  echo "$librespot_version" | sudo tee /usr/local/lib/hearth/go-librespot.version >/dev/null
  rm -rf "$work"
fi
if ! id hearth-speaker >/dev/null 2>&1; then
  sudo useradd --system --user-group --home-dir /var/lib/hearth-speaker --shell /usr/sbin/nologin hearth-speaker
fi
sudo usermod -aG audio hearth-speaker
# Its config and, after deploy/speaker-login.ps1, its Spotify sign-in (state.json). Nobody else reads it.
sudo install -d -m 700 -o hearth-speaker -g hearth-speaker /var/lib/hearth-speaker
# Rewritten on every run; the sign-in lives in state.json and is kept.
sudo install -m 600 -o hearth-speaker -g hearth-speaker /dev/stdin /var/lib/hearth-speaker/config.yml <<'EOF'
# Written by deploy/pi/provision.sh; edits here are replaced when it runs again.
device_name: Hearth panel
device_type: speaker
audio_backend: alsa
# bluez-alsa's PCM: the Bluetooth speaker connected most recently.
audio_device: bluealsa
initial_volume: 60
# Only reachable through the signed-in account, not announced to everyone on the network.
zeroconf_enabled: false
# Signed in once with a code (deploy/speaker-login.ps1 shows the link); opens no port to do it.
credentials:
  type: device_auth
EOF
sudo install -m 644 "$(dirname "$0")/hearth-speaker.service" /etc/systemd/system/hearth-speaker.service

echo "== Kiosk service"
sudo install -m 644 "$(dirname "$0")/hearth-kiosk.service" /etc/systemd/system/hearth-kiosk.service
# The deploy script restarts the kiosk, and speaker-login.ps1 the speaker; allow just those
# without a password.
# Checked before it is installed: a broken sudoers file would lock sudo out entirely.
sudoers="$(mktemp)"
printf '%s\n' \
  "$USER ALL=(root) NOPASSWD: /usr/bin/systemctl restart hearth-kiosk" \
  "$USER ALL=(root) NOPASSWD: /usr/bin/systemctl restart hearth-speaker" >"$sudoers"
sudo visudo -cqf "$sudoers"
sudo install -m 440 -o root -g root "$sudoers" /etc/sudoers.d/hearth-kiosk
rm -f "$sudoers"
# A desktop login (LightDM on the desktop edition) would fight the kiosk for the screen.
if [ -L /etc/systemd/system/display-manager.service ]; then
  manager="$(basename "$(readlink -f /etc/systemd/system/display-manager.service)" .service)"
  sudo systemctl disable "$manager"
  echo "Turned off the desktop login ($manager) from the next boot."
fi
sudo systemctl daemon-reload
sudo systemctl enable hearth-kiosk
sudo systemctl enable bluetooth bluealsa hearth-speaker
sudo systemctl set-default graphical.target

echo "== Watchdog"
# systemd pets the Pi's hardware watchdog; if the system hangs for 15 s, the Pi reboots.
sudo mkdir -p /etc/systemd/system.conf.d
printf '[Manager]\nRuntimeWatchdogSec=15s\n' | sudo tee /etc/systemd/system.conf.d/watchdog.conf >/dev/null

echo
echo "Done. Reboot the Pi (sudo reboot) to start the kiosk, then deploy from the PC (deploy/deploy.ps1)."
echo "To play Spotify through Bluetooth speakers, sign the panel in once: deploy/speaker-login.ps1 on the PC."
