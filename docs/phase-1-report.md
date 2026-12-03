# Hearth: Phase 1 report

Wall-mounted smart home touchscreen (Raspberry Pi 5, 15.6" 1920×1080 touch panel).
Research and plan only. No app code exists yet. "Hearth" is a working name; renaming is two folder renames.

Prices and free tiers were checked on 2026-11-30. Items marked **(verify)** had conflicting sources and should be confirmed on the vendor page when you create the account.

> **As built (2026-12-01).** This is the plan as written before any code. Where the code went another way, the [README](../README.md) is current. The differences that concern how integrations connect:
>
> - **Nest** connects directly through Google's Smart Device Management API (`src/Hearth.Infrastructure/Nest`, set up with `deploy/nest-auth.ps1`), not through Home Assistant.
> - **Hue** pins the bridge certificate's own SHA-256 fingerprint (read by `deploy/hue-pair.ps1`, which also pins the pairing request to it), rather than Signify's root CA.
> - **Secrets** are in `/opt/hearth/.env`, owned by the login user with mode 600 (docker compose reads it as that user), not root-owned. There is no SQLite yet: Spotify's rotated refresh token is kept in a file in `/opt/hearth/data`, which only the container's user can read.
> - **Spotify** asks only for the playback scopes the backend uses (read and control playback); playlists and library browsing are not built.
> - **Plugs and Ring** come through Home Assistant (2026-12-03): it runs as a container on the Pi, the Smart Life (Tuya) and Ring accounts are signed in to there once, and Hearth uses only its WebSocket and REST APIs with a long-lived token (`src/Hearth.Infrastructure/HomeAssistant`). Ring's picture is a still of the latest recording, proxied by the API; live video (#75) is not built. The calendar is still simulated.

## Decisions at a glance

| Decision | Recommendation | Alternative |
|---|---|---|
| Pi OS / kiosk | Raspberry Pi OS Lite 64-bit + Cage (Wayland) + Chromium kiosk | Native Flutter app via flutter-pi |
| Frontend | React 19 + Vite + TypeScript, Motion for animation | SvelteKit + GSAP |
| Backend | .NET 10 / ASP.NET Core + SignalR | Node 24 + Fastify + ws |
| Device layer | Hybrid: direct adapters for Hue, Spotify, traffic; Home Assistant for everything else | Everything through Home Assistant |
| Backend location | On the Pi | Windows PC |
| Traffic provider | TomTom (routing + traffic tiles) on MapLibre GL | Google Routes + Maps JS |
| Repos | Two: `hearth-ui`, `hearth-services` (your existing convention) | One monorepo |

The frontend and backend picks match what you already run in `hollowhum-*` and `neighborhood-hub-*` (React 19/Vite/oxlint/Vitest, .NET 10/SignalR), so tooling and CI can be copied over.

---

## 1. Feature list

Priority: **MVP** / **v2** / **Stretch**. Effort: **S** (under a day), **M** (2 to 4 days), **L** (a week or more). Approve by number.

### Home Control

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 1 | Hue rooms and zones: on/off and brightness slider per room | MVP | M | Hue bridge (v2 API), app key from link-button press |
| 2 | Per-light color and color-temperature picker | MVP | M | #1 |
| 3 | Hue scene recall per room, including dynamic scenes | MVP | S | #1 |
| 4 | Live light state via Hue event stream (changes from the Hue app or switches appear within a second) | MVP | M | #1 |
| 5 | Whole-home master controls: all off, all on, dim all | MVP | S | #1 |
| 6 | Smart plug on/off tiles | MVP | S–M | **Plug brand and model (open question)** |
| 7 | Plug power draw and daily energy per plug | v2 | M | Plugs with energy monitoring |
| 8 | Favorites row: pin any light, plug, scene or routine to Home | MVP | S | none |
| 9 | Custom groups ("virtual rooms" spanning Hue and plugs) | v2 | S | #1, #6 |
| 10 | Adaptive lighting: color temperature follows the sun through the day | v2 | M | #1, location |
| 11 | Thermostat tile: setpoint, mode, current temperature | v2 | M | Thermostat hardware, Home Assistant |
| 12 | Generic Home Assistant entity tiles (blinds, fans, locks, sensors) | v2 | M | Home Assistant |
| 13 | Energy dashboard: today, week, top consumers | v2 | M | #7 |
| 14 | Interactive floor plan with tappable lights | Stretch | L | A floor plan drawing from you |
| 15 | Hue gradient and entertainment-area effects | Stretch | M | Gradient-capable lights |

### Media

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 16 | Now playing: album art, track, artist, progress | MVP | M | Spotify Premium, Spotify developer app |
| 17 | Transport: play/pause, skip, seek, shuffle, repeat, volume | MVP | S | #16 |
| 18 | Spotify Connect device switcher | MVP | S | #16 |
| 19 | Playlists and library browser, tap to play | MVP | M | #16 |
| 20 | Search (tracks, albums, artists, playlists) | v2 | M | #16, on-screen keyboard (#93) |
| 21 | Queue view and add-to-queue | v2 | S | #16 |
| 22 | UI accent color extracted from the current album art | v2 | S | #16 |
| 23 | Pi as a Spotify Connect speaker (go-librespot) | v2 | S | Speaker or DAC on the Pi |
| 24 | Lights follow album-art colors | Stretch | M | #1, #22 |
| 25 | Multi-room speaker control (Sonos, Cast, AirPlay) | Stretch | M | Speakers, Home Assistant |
| 26 | Radio and podcast shortcuts | Stretch | S | #16 |
| 27 | Lyrics | Stretch | M | No official Spotify lyrics API; paid third party (Musixmatch) |

### Info and Glanceables

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 28 | Clock and date, readable from across the room | MVP | S | none |
| 29 | Weather: now, hourly, 7-day | MVP | S | Open-Meteo (free, no key) |
| 30 | Commute times to saved destinations, with delay vs. typical | MVP | M | TomTom key, your destinations |
| 31 | Live traffic map with route overlays | MVP | M | TomTom tiles, MapLibre GL |
| 32 | Calendar agenda (today and next) | MVP | M | Google Calendar OAuth, or ICS URLs |
| 33 | Sunrise, sunset, moon phase | MVP | S | Location |
| 34 | Animated weather radar | v2 | M | RainViewer (free tiles) |
| 35 | Severe weather alerts banner | v2 | S | NWS API (US, free) |
| 36 | "Leave by" alert combining the next calendar event and live traffic | v2 | M | #30, #32 |
| 37 | Air quality, pollen, UV | v2 | S | Open-Meteo air quality (free) |
| 38 | Indoor temperature and humidity | v2 | S | A sensor (Hue motion sensors report temperature) |
| 39 | Trash and recycling day reminder | v2 | S | Your schedule |
| 40 | Morning briefing card: weather, first event, commute | v2 | M | #29, #30, #32 |
| 41 | Birthdays and countdowns | v2 | S | #32 |
| 42 | Transit departures | Stretch | M | Local agency GTFS-RT feed |
| 43 | News headlines | Stretch | S | RSS feeds |
| 44 | Sports scores, stock tickers | Stretch | S | Free-tier APIs |

### Automation

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 45 | Routine engine: one tap runs a list of actions across integrations | MVP | M | Config file |
| 46 | "Goodnight": lights off, plugs off, music pause, screen to night mode | MVP | S | #45 |
| 47 | Good morning, Leaving, Movie, Dinner routines | v2 | S | #45 |
| 48 | Sunrise and sunset triggered scenes | v2 | M | #45, location |
| 49 | Schedules and device countdown timers ("plug off in 30 min") | v2 | M | #45 |
| 50 | Presence detection (home/away per person) | v2 | M | Home Assistant companion app on phones |
| 51 | Arrive and leave automations | v2 | M | #50 |
| 52 | Vacation mode: simulated occupancy lighting | Stretch | S | #49 |
| 53 | On-screen visual routine editor | Stretch | L | #45 |
| 54 | Describe an automation in plain language (LLM) | Stretch | L | Claude API key, usage cost |

### Ambient / Idle

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 55 | Dark, light, and auto (sun-based) themes | MVP | S | none |
| 56 | Idle screen: large clock, weather, next event | MVP | S | none |
| 57 | Scheduled brightness and night mode (very dim, warm, or screen off) | MVP | S | Panel must accept DDC/CI brightness, otherwise on/off only |
| 58 | Wake on touch, sleep after idle | MVP | S | none |
| 59 | Wake on approach (mmWave presence sensor) | v2 | M | LD2410-class sensor, about $10 |
| 60 | Auto-brightness from an ambient light sensor | v2 | M | VEML7700 or BH1750 on I2C, about $5 |
| 61 | Photo frame with slow transitions | v2 | M | Photo source (local folder, NAS, Immich, or iCloud shared album) |
| 62 | Now-playing ambient screen (full-bleed art) | v2 | S | #16 |
| 63 | Pixel shift on idle screens | v2 | S | none |
| 64 | Weather-reactive or generative ambient backgrounds | Stretch | M | #29 |

### Family and Productivity

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 65 | Multiple named timers with alarm sound | MVP | S | Speaker for the alarm |
| 66 | Grocery list | v2 | M | none |
| 67 | Phone companion (PWA on your LAN: grocery list, routines, remote) | v2 | M | #77 for access control |
| 68 | Family message board and sticky notes | v2 | S | none |
| 69 | Guest mode: simplified controls, Wi-Fi QR code, hides personal data | v2 | S | Guest Wi-Fi details |
| 70 | Tonight's dinner from your `whats-for-dinner` service | Stretch | M | That service reachable from the Pi |
| 71 | Chore chart | Stretch | M | none |
| 72 | Package tracking | Stretch | L | 17TRACK or AfterShip key; carrier coverage is uneven |
| 73 | Spoken announcements (TTS) | Stretch | M | Speaker, Piper TTS |

### Security

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 74 | Camera live view grid | v2 | L | RTSP/ONVIF cameras, go2rtc |
| 75 | Doorbell press: popup with live video | v2 | L | Doorbell brand (open question) |
| 76 | Door and window sensor status | v2 | S | Sensors, Home Assistant |
| 77 | PIN lock for sensitive actions and for phone access | v2 | S | none |
| 78 | Activity log (what changed, when, from where) | v2 | S | none |
| 79 | Lock control | Stretch | M | Smart lock, #77 |
| 80 | Alarm panel arm/disarm | Stretch | M | Alarm system, #77 |
| 81 | Motion event timeline with clips | Stretch | M | Frigate, extra storage |
| 82 | Leak and smoke alerts as full-screen takeover | Stretch | S | Sensors |

### Voice

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 83 | Local wake word and voice commands | Stretch | L | USB mic array, Home Assistant Assist / Wyoming |
| 84 | Conversational assistant (LLM) | Stretch | L | #83, Claude API key |

### System

| # | Feature | Pri | Eff | Dependencies |
|---|---|---|---|---|
| 85 | Realtime hub: every state change pushed to the UI over SignalR | MVP | M | none |
| 86 | Settings screen: rooms shown, destinations, theme, brightness schedule | MVP | M | none |
| 87 | One-command deploy from the Windows PC | MVP | M | SSH key to the Pi |
| 88 | Kiosk watchdog: auto-start on boot, restart on crash or freeze | MVP | S | none |
| 89 | Health screen: integration status, CPU temperature, versions | MVP | S | none |
| 90 | Clear offline and degraded states per integration | MVP | S | none |
| 91 | Screen-clean mode (touch locked for 30 seconds) | MVP | S | none |
| 92 | Touch feedback: press states and optional click sound | MVP | S | none |
| 93 | Custom on-screen keyboard | v2 | M | none |
| 94 | Config backup and restore | v2 | S | none |
| 95 | Remote access via Tailscale | v2 | S | Free Tailscale account |
| 96 | Support for a second panel in another room | Stretch | M | Second Pi and screen |

MVP total: 34 features. My estimate is 5 to 7 weeks of evenings.

---

## 2. Architecture

```mermaid
flowchart LR
  subgraph PI["Raspberry Pi 5 (wall)"]
    direction TB
    subgraph KIOSK["Kiosk"]
      CAGE["Cage (Wayland)"] --> CHR["Chromium kiosk"]
      CHR --> UI["hearth-ui<br/>React SPA"]
    end
    subgraph SVC["hearth-services (.NET 10)"]
      API["REST API<br/>commands + queries"]
      HUB["SignalR hub<br/>state push"]
      STATE["In-memory state store<br/>+ routine engine + scheduler"]
      subgraph AD["Integration adapters"]
        A1["Hue adapter"]
        A2["Spotify adapter"]
        A3["Traffic adapter"]
        A4["Weather / Calendar"]
        A5["Plug adapter<br/>(brand TBD)"]
        A6["Home Assistant adapter"]
        A7["Display adapter<br/>brightness, sleep, sensors"]
      end
      DB[("SQLite<br/>settings, lists, tokens")]
      SEC["Secrets<br/>env file 0600 +<br/>Data Protection keys"]
    end
    NGINX["nginx<br/>static UI + reverse proxy"]
    HA["Home Assistant<br/>(container, v2)"]
    GO2["go2rtc (v2)"]
    UI <-->|"HTTP + WebSocket<br/>localhost"| NGINX
    NGINX --> API
    NGINX --> HUB
    API --> STATE
    STATE --> HUB
    STATE <--> AD
    AD --> DB
    AD --> SEC
    A6 <-->|WebSocket API| HA
  end

  A1 <-->|"HTTPS + SSE event stream<br/>LAN"| HUE["Hue Bridge"]
  A5 <-->|LAN| PLUGS["Smart plugs"]
  A2 <-->|"HTTPS, OAuth refresh token"| SPOT["Spotify Web API"]
  A3 -->|HTTPS| TT["TomTom Routing"]
  UI -->|"map tiles via proxy"| TT
  A4 -->|HTTPS| WX["Open-Meteo / Google Calendar"]
  HA <--> LONG["Thermostat, sensors,<br/>locks, Matter devices"]
  GO2 <-->|RTSP| CAM["Cameras / doorbell"]
  UI <-->|WebRTC| GO2

  PC["Windows PC<br/>dev + deploy.ps1"] -->|"SSH (key auth)"| PI
  PHONE["Phone PWA (v2)"] -->|"LAN, PIN + device token"| NGINX
```

Key points:

- **One source of truth.** Adapters normalize every device into a common model (`Light`, `Switch`, `MediaPlayer`, `Sensor`) held in an in-memory state store. The UI never talks to Hue or Spotify directly.
- **Realtime.** Hue pushes via its SSE event stream. Spotify has no push API, so the backend polls playback every 1 to 2 seconds while playing and every 10 seconds when idle, and the UI interpolates progress locally. Home Assistant pushes over its WebSocket. All of it fans out to the UI through one SignalR hub as small state diffs.
- **Commands** go over REST with optimistic UI updates, reconciled by the next state push.
- **Secrets.** API keys sit in a root-owned env file (mode 0600) on the Pi. OAuth refresh tokens are stored in SQLite, encrypted with ASP.NET Data Protection. Nothing secret is committed; each repo has an `.env.example`. Map tile requests go through the backend proxy so the TomTom key never reaches the browser.
- **Auth.** The kiosk browser is trusted over localhost. Anything arriving from the LAN (phone PWA) needs a PIN-issued device token. No ports are forwarded to the internet; remote access is Tailscale only.
- **Config.** Structural config (rooms layout, destinations, routines) is a versioned YAML file. User-editable settings live in SQLite and are changed from the Settings screen.

---

## 3. Tech stack

### Pi OS and kiosk

**Recommend: Raspberry Pi OS Lite (64-bit) + Cage + Chromium in kiosk mode.**

- Lite has no desktop, so boot to UI is about 15 to 20 seconds from NVMe and there is nothing to accidentally expose.
- Cage is a single-window Wayland compositor built for kiosks. Chromium on the Pi 5 has GPU compositing under Wayland, which is what makes 60fps transforms and opacity animations work.
- First-party OS means the best driver and firmware support for Pi 5, plus `rpi-eeprom` and unattended security updates.
- Web UI means you develop and preview on the Windows PC in a normal browser at 1920×1080.

**Alternative: Flutter with flutter-pi.** Renders straight to the GPU with no browser, starts faster and uses less RAM. I'm not recommending it because it means Dart and a second toolchain, map and video components are weaker on embedded Linux, and you already have a React codebase style to reuse.

Considered and rejected: Qt/QML (best raw performance, slowest to build custom UI in, licensing friction), Android (poor Pi 5 support), full desktop + browser (slower boot, more to break).

### Frontend

**Recommend: React 19 + Vite + TypeScript, Motion (formerly Framer Motion) for animation, Zustand for realtime state, MapLibre GL JS for maps, hand-written CSS with design tokens (no component library).**

- Motion gives spring physics, layout animations and drag gestures, which cover sliders, sheet transitions and card expansion.
- Rule for 60fps on the Pi: animate only `transform` and `opacity`, limit `backdrop-filter` blur to small areas, and test on the Pi early. This is a real constraint and drives the visual design in section 8.
- No stock component library, because the goal is a custom look. Radix primitives only where accessibility behavior is fiddly (sliders, dialogs).

**Alternative: SvelteKit + GSAP.** Smaller runtime and slightly less main-thread work on the Pi. A reasonable choice if you want to learn Svelte; otherwise React's advantage is that you already use it.

### Backend

**Recommend: .NET 10, ASP.NET Core minimal APIs + SignalR, SQLite via EF Core, hosted services for each adapter.**

- Runs natively on linux-arm64 and idles at roughly 80 to 120 MB.
- SignalR handles reconnects and backpressure, and you already use `@microsoft/signalr` in `hollowhum-ui`.
- `HttpClient` supports the Hue SSE stream directly. The bridge uses a self-signed certificate chained to a Signify root CA; the adapter will pin that CA rather than disabling validation.

**Alternative: Node 24 + Fastify + TypeScript.** One language across both repos and shared types without code generation. Weaker fit for long-running background workers, and you lose your existing .NET project template.

### Home Assistant or direct?

**Recommend: hybrid.**

- **Direct adapters** for Hue, Spotify and traffic. These are the features you'll touch most, where latency and full API coverage matter. Home Assistant's Spotify integration has no search or playlist browsing, and its Hue integration hides parts of the v2 API (gradients, entertainment areas, dynamic scene control).
- **Home Assistant behind a single adapter** for everything else: thermostat, sensors, locks, presence, Matter and Tuya devices, cameras. HA has around 3,000 integrations; writing each one yourself is not worth it. Your UI stays fully custom because HA is only used through its WebSocket API and its own dashboard is never shown.
- HA is **not needed for the MVP** unless your plugs are Tuya or Matter. If they are Kasa or Shelly, a direct local adapter is small. HA gets added in v2 as a container on the Pi.

**Alternative: everything through HA.** Less code and one integration to maintain. The cost is that the core experience depends on HA's entity model and release cadence, and Spotify would still need a direct adapter, so the saving is smaller than it looks.

---

## 4. Where the backend runs

**Recommend: on the Pi.**

| | On the Pi | On the Windows PC |
|---|---|---|
| Uptime | Always on, about 5 W | Dies when the PC sleeps, reboots for updates, or is off |
| Works with PC off | Yes | No. The wall panel would show an error screen |
| Latency | UI to backend over localhost | LAN hop, plus Wi-Fi if the PC is wireless |
| Security | One hardened device holds all secrets; nothing listens on your daily-use PC | Firewall hole on the PC; secrets on a machine that browses the web |
| Performance | Pi 5 is ample for this workload | More headroom, not needed |
| Dev loop | Develop on PC, deploy over SSH | Slightly simpler |

A wall panel that controls lights has to work at 2 a.m. with the PC off. The Windows PC stays the development and deployment machine. During development the UI dev server on the PC can point at either a local backend with fake adapters or the real backend on the Pi.

---

## 5. Repo plan

Two repos, matching your existing `<name>-ui` / `<name>-services` convention. A monorepo would make shared API types slightly easier, but that is solved by generating the TypeScript client from the backend's OpenAPI document, and two repos let you reuse your existing CI workflows and CLAUDE.md conventions unchanged. Pi provisioning lives in `hearth-services/deploy/pi` rather than a third repo.

Both are created locally with `git init`, README, .gitignore, MIT license and empty folders. Nothing is committed or pushed.

### `C:\code\Git\hearth-services`

```
src/
  Hearth.Api/             minimal APIs, SignalR hub, composition root
  Hearth.Application/     state store, routine engine, scheduler, ports
  Hearth.Domain/          device model, routines, value objects
  Hearth.Infrastructure/  adapters: Hue, Spotify, TomTom, Weather, Plugs, HomeAssistant, Display
tests/
  Hearth.UnitTests/
  Hearth.IntegrationTests/   adapters against recorded HTTP fixtures
deploy/
  docker-compose.yml      services, ui, (v2) homeassistant, go2rtc
  pi/                     provisioning script, kiosk systemd units, Cage config
  deploy.ps1              build, ship, restart from the Windows PC
docs/                     this report, ADRs
```

Tooling: .NET 10 SDK pinned in `global.json`, central package management, `.editorconfig` + `dotnet format`, analyzers with warnings as errors, xUnit on Microsoft.Testing.Platform, GitHub Actions CI (restore, build, format check, test, arm64 container image). Same shape as `hollowhum-services`.

### `C:\code\Git\hearth-ui`

```
src/
  app/          shell, navigation, theme provider
  screens/      Home, Lights, Music, Traffic, Idle, Settings
  components/   Tile, Slider, Sheet, Dial, ...
  design/       tokens.css, themes, motion presets
  state/        SignalR client, Zustand stores
  api/          generated OpenAPI client
public/
tests/
docs/mockups/   concepts.html
```

Tooling: Vite, TypeScript strict, oxlint, Prettier, Vitest + Testing Library, Playwright for a small set of 1920×1080 visual checks, GitHub Actions CI (lint, typecheck, test, build, nginx image). Same shape as `hollowhum-ui`.

---

## 6. Hardware and setup checklist

**Read first: the Pi 5 USB-C port is power input only.** It does not output video. A single USB-C cable to the screen will not work. You need micro-HDMI to the panel's HDMI (or mini-HDMI) input for video, plus USB-A (Pi) to the panel's USB-C data port for touch. Check that your panel has an HDMI input and takes touch over USB separately.

Power
- [ ] Official Raspberry Pi 27W USB-C PD supply for the Pi. Weaker supplies cap USB current and can block NVMe boot.
- [ ] Separate supply for the screen. 15.6" panels draw 8 to 15 W, which is more than the Pi's USB ports provide.
- [ ] Recessed outlet box behind the panel, or in-wall rated cable run by an electrician. Do not run ordinary power cords inside a wall.

Cooling
- [ ] Official Active Cooler. The Pi 5 throttles without it, and the space behind a wall-mounted screen is warm. Leave an air gap.

Storage
- [ ] NVMe SSD on the M.2 HAT+ (or the official SSD kit), 256 GB. Faster boot and far better write endurance than SD. Boot directly from NVMe.
- [ ] If staying on SD for now: A2-class, high-endurance card, logs in RAM.

Mounting
- [ ] VESA 75 or 100 slim wall mount; confirm the panel has VESA holes (many portable monitors do not, and need an adhesive or clamp frame).
- [ ] Pi mounted behind the panel with short right-angle micro-HDMI and USB cables.
- [ ] Decide portrait or landscape before designing (plan assumes landscape).

Display behavior
- [ ] Test `ddcutil` brightness control over HDMI. If the panel ignores DDC/CI, the fallback is screen on/off via `wlopm` plus a dark UI, with no smooth dimming.
- [ ] Night schedule and idle sleep (features #57, #58), wake on touch.
- [ ] Optional sensors on GPIO/I2C: LD2410 mmWave for approach wake (#59), VEML7700 for auto-brightness (#60).
- [ ] Confirm the touch controller reports multi-touch under Wayland (`libinput debug-events`).

OS and kiosk
- [ ] Flash Raspberry Pi OS Lite 64-bit with Raspberry Pi Imager: hostname `hearth`, SSH key only (password login off), Wi-Fi or preferably Ethernet.
- [ ] Update EEPROM, set NVMe first in boot order.
- [ ] Provisioning script installs Cage, Chromium, Docker; creates a non-root `kiosk` user; installs a systemd unit that starts Cage + Chromium on tty1 with restart-on-failure.
- [ ] Chromium flags: kiosk, no first-run UI, no pinch zoom, no overscroll navigation, no error dialogs.
- [ ] Hardware watchdog enabled; unattended security upgrades on.
- [ ] DHCP reservation for the Pi and for the Hue bridge on your router.

Deploy and remote updates from the PC
- [ ] SSH key from this PC to the Pi.
- [ ] `deploy.ps1`: builds the UI and a linux-arm64 backend, copies them over SSH, restarts the services, and tells the kiosk to reload. Target is under 60 seconds end to end.
- [ ] Later: GitHub Actions builds arm64 images, and the Pi pulls on a tag. Needs a GitHub remote, which I will not create without asking.
- [ ] Optional: Tailscale for deploying and checking in when away from home.

---

## 7. Accounts and API keys

| Service | For | Link | Cost and limits |
|---|---|---|---|
| Philips Hue | Lighting | No account. Press the bridge link button once during setup to mint a local app key. Docs: https://developers.meethue.com | Free, fully local |
| Spotify | Music | https://developer.spotify.com/dashboard | **Requires Spotify Premium** (about $12/month individual). Playback control has always needed Premium; since February 2026 the developer app owner must also hold Premium, and development-mode apps are limited to one client ID and five users. Redirect URI must be HTTPS or `http://127.0.0.1`. |
| TomTom | Commute times, traffic tiles | https://developer.tomtom.com | Free: 2,500 non-tile requests/day and 50,000 tile requests/day **(verify tile figure)**. No card needed. Requests over the limit are rejected, not billed. |
| Open-Meteo | Weather, air quality | https://open-meteo.com | Free for non-commercial use, no key, 10,000 calls/day |
| Google Cloud | Calendar (#32) | https://console.cloud.google.com | Calendar API is free. OAuth app stays in "testing" mode for personal use; refresh tokens in testing mode expire every 7 days unless the app is published, so ICS URLs are the low-friction alternative. |
| RainViewer | Radar (v2) | https://www.rainviewer.com/api.html | Free tiles, no key, personal use |
| NWS | Weather alerts (v2, US only) | https://www.weather.gov/documentation/services-web-api | Free, no key |
| Tailscale | Remote access (v2) | https://tailscale.com | Free personal plan |
| GitHub | Remotes and CI (optional) | https://github.com | Free for private repos |
| Smart plug vendor | Plugs | Depends on brand | Kasa and Shelly work locally with no cloud key. Tuya needs a cloud developer account or re-flashing. |

### Traffic provider comparison

Assumed load: 3 destinations refreshed every 5 minutes from 6 a.m. to 10 p.m. is about 580 route requests/day, or 17,000/month. The map loads once per kiosk page load, so map-load billing is negligible with every provider.

| Provider | Free tier | Fits assumed load free? | After free tier | Card required | Notes |
|---|---|---|---|---|---|
| **TomTom** | 2,500 routing requests/day | Yes, with 4× headroom | About $0.75 per 1,000 **(verify)** | No | Daily reset means no end-of-month surprise. Traffic flow and incident tiles included. Works with MapLibre. |
| Google Routes | 10,000/month on Essentials SKUs; traffic-aware routing is a Pro SKU at 5,000/month | No. Needs polling cut to commute windows (about 2,200/month) | About $10 per 1,000 for Pro **(verify)** | Yes | Best ETA accuracy. Unthrottled polling at the assumed load would cost roughly $120/month, so a budget cap is mandatory. |
| HERE | 1,000 requests/day per HERE's plans page; other sources say 5,000 to 30,000/month **(verify)** | Yes, with less headroom | About $0.75 to $1 per 1,000 **(verify)** | Yes for the Base plan | Good data. Free-tier terms are the least clear of the four. |
| Mapbox | 50,000 map loads/month; Directions reported as 100,000/month **(verify)** | Yes | About $2 per 1,000 | No | Best-looking map styling. Traffic-aware routing uses the `driving-traffic` profile. |

**Recommendation: TomTom**, rendered with MapLibre GL using a custom dark and light map style that matches the UI. The traffic adapter sits behind an interface, so switching to Google later is a single adapter.

---

## 8. UI design direction

A clickable mockup of the Home screen in all three concepts is at `C:\code\Git\hearth-ui\docs\mockups\concepts.html`. Open it in a browser and use the switcher at the top. It is static HTML for judging look and layout, not app code.

### Concepts

**A. Obsidian.** True-black background, off-white type, one accent color taken from the current album art (amber when nothing plays). Tiles are flat with hairline borders; an "on" tile fills with the light's actual color. Very large numerals. Looks like a high-end audio device, disappears into the wall at night, and is the cheapest to render at 60fps. **My pick for the default.**

**B. Paper.** Warm off-white background, near-black ink, serif display type (Fraunces, which you already use) with a clean sans for controls. Soft shadows, generous whitespace, thin rules instead of boxes. Reads like a printed daily page. Best in a bright room during the day; pairs with Obsidian as its light-mode counterpart.

**C. Aurora.** Slow-moving color gradient background driven by time of day and by the music, with translucent glass tiles. The most striking of the three. Also the most GPU-heavy: blur over a moving gradient at 1080p is where the Pi 5 is most likely to drop frames, so it would ship with pre-rendered gradients and limited blur.

A reasonable outcome is A for dark, B for light, auto-switching at sunrise and sunset, with C's gradient reserved for the idle screen.

### Shared rules

- Touch targets at least 72 px; primary controls 96 px or more. Sliders are the full tile, not a thin track.
- Type scale: clock 200 px+, headline numbers 96 px, tile titles 32 px, nothing under 22 px.
- Three reading distances: across the room (time, weather, commute), arm's length (room tiles, now playing), and touching (detail sheets).
- Motion: 200 to 350 ms springs, shared-element transitions from tile to detail sheet, nothing that blocks input.
- Every tap gets visible feedback within 50 ms; state changes are optimistic.

### Screens and navigation

Persistent left rail with five destinations, plus sheets that slide over the current screen. No deep hierarchies; everything is at most two taps away.

1. **Home.** Clock and weather, commute card, now-playing card, room tiles, favorites and routines row.
2. **Lights.** All rooms and zones. Tap toggles, drag across a tile sets brightness, long-press opens a room sheet with per-light color, temperature and scenes. Plugs appear here too.
3. **Music.** Full-bleed art, transport, device switcher, playlists, queue, search.
4. **Traffic.** Full map with destinations list and route alternatives.
5. **More.** Calendar, timers, cameras (v2), grocery list (v2), settings, health.
- **Idle.** Appears after inactivity: clock, weather, next event, or photos. Any touch returns to Home.
- **Global.** A mini now-playing bar on every screen, swipe down from the top for quick settings (brightness, theme, screen-clean mode, Goodnight).

---

## 9. Risks and open questions

### Risks

| Risk | Impact | Mitigation |
|---|---|---|
| Pi 5 USB-C does not carry video | The panel may not connect as expected | Confirm the panel has HDMI in and separate USB touch (section 6) |
| Panel ignores DDC/CI brightness | No smooth dimming; a lit screen in a dark room | Test on day one; fall back to on/off plus near-black UI; return window if it matters to you |
| Spotify API restrictions | In February 2026 Spotify tightened development-mode access and reduced the available endpoints; the status of some endpoints for new apps is unclear | First task of Phase 2 is a one-day spike to verify playback state, control, devices, playlists and search with a fresh client ID. Recommendations and audio-features endpoints are gone, so nothing is planned on them. |
| Spotify has no push API | Now-playing can lag a second or two | Adaptive polling plus local progress interpolation |
| Chromium on the Pi has no Widevine | The panel cannot be a Spotify player through the Web Playback SDK | Use go-librespot (#23) if you want audio from the Pi |
| Blur and large animated gradients on the Pi GPU | Dropped frames in concept C | Performance budget, test on real hardware in week one |
| Pi 5 has no hardware H.264 decode | Camera feeds use CPU | Fine for one to four 1080p streams; use sub-streams in the grid |
| Google Photos API no longer exposes your library (since March 2025) | Photo frame cannot read Google Photos albums | Local folder, NAS, Immich, or iCloud shared album |
| Google OAuth testing-mode tokens expire after 7 days | Calendar disconnects weekly | Publish the app (no verification needed for personal use below the user cap) or use ICS |
| IPS image retention from static UI | Faint ghosting over months | Idle screen, pixel shift (#63), night screen-off |
| Tuya plugs | Cloud dependency, flaky local control | Route through Home Assistant, or pick different plugs |
| Wi-Fi to the wall | Stutter in streams and realtime updates | Ethernet if a run is feasible |

### What I need from you

1. **Smart plugs: brand and model.** This decides whether plugs are a small direct adapter (Kasa, Shelly) or need Home Assistant in the MVP (Tuya, Matter). I have not designed the plug integration and won't until you answer.
2. **Screen model**, so I can check inputs, power draw, DDC/CI, VESA holes and the touch controller.
3. **Pi 5 RAM** (4, 8 or 16 GB). 8 GB or more if Home Assistant and cameras will run on it.
4. **Commute destinations** and whose commutes, plus the hours they matter.
5. **Spotify Premium:** confirm you have it. Should the panel itself play audio, or only control other speakers?
6. **Calendar provider:** Google, Outlook, iCloud?
7. **Other devices you own or plan to buy:** thermostat, cameras, doorbell, locks, sensors, speakers.
8. **Home Assistant:** do you already run it anywhere?
9. **Landscape or portrait**, and which room. Wired Ethernet possible?
10. **Household:** how many people, phone platforms, kids using the panel?
11. **Visual concept:** A, B, C or a mix.
12. **Name:** keep "Hearth" or change it.
13. **GitHub:** do you want remotes and CI created, private?

---

## 10. Roadmap

**Phase 2: MVP (5 to 7 weeks).** Goal: on the wall and used daily.
1. Week 1: Spotify API spike; Pi provisioning, kiosk boot, deploy script; performance test of the chosen concept on the real panel; brightness control test.
2. Weeks 2 to 3: backend core (#85), Hue (#1 to #5), design system and Home and Lights screens, favorites (#8).
3. Week 4: Spotify (#16 to #19), Music screen.
4. Week 5: traffic (#30, #31), weather and clock (#28, #29, #33), calendar (#32).
5. Weeks 6 to 7: plugs (#6), routines and Goodnight (#45, #46), idle, themes, brightness (#55 to #58), timers (#65), system features (#86 to #92), polish.

**Phase 3: v2 (6 to 8 weeks, in any order you prefer).**
- Home Assistant adapter, then thermostat, sensors, presence and energy (#7, #9 to #13, #50, #51).
- Proximity wake and auto-brightness hardware (#59, #60), photo frame (#61).
- Search, queue, on-screen keyboard, Pi as speaker (#20 to #23, #93).
- Radar, alerts, leave-by, briefing (#34 to #41).
- Phone PWA, grocery list, guest mode, PIN (#66 to #69, #77, #78).
- Cameras and doorbell (#74 to #76).
- More routines, schedules, backup, Tailscale (#47 to #49, #94, #95).

**Phase 4: Stretch.** Voice (#83, #84), floor plan (#14), light-music sync (#24), routine editor and LLM automations (#53, #54), security extras (#79 to #82), second panel (#96), and the rest.

---

## 11. Answers received (2026-11-30)

| Topic | Answer | Effect on the plan |
|---|---|---|
| Pi RAM | 8 GB | Enough for Home Assistant on the Pi |
| Screen | EVICIV 15.6" touch, 1 mini-HDMI, 2 USB-C, 3.5 mm, glossy IPS, 350 nits, ports on left edge | Compatible. Needs micro-HDMI to mini-HDMI cable, own power supply, right-angle plugs. Linux touch, power-loss behavior, DDC/CI and VESA still to test |
| Orientation | Landscape | As planned |
| Spotify | Premium; panel controls other speakers only | #23 not needed for the panel itself |
| Speakers | Sonos in one room; a Bluetooth device in another | Sonos works via Spotify Connect. Bluetooth room needs Pi pairing (#23) or a Connect streamer |
| Thermostat | Nest | Via Home Assistant: Google Device Access ($5 one-time) or Matter on newer models. **Built instead as a direct adapter** on Google Device Access (2026-12-01; see "As built" at the top) |
| Cameras | Ring | Home Assistant Ring integration, cloud-based. Doorbell popup yes, live grid best-effort |
| Home Assistant | Not running today | Added as first v2 item |
| Commute | Two work destinations in Richmond, VA; both leave between 6 and 9 a.m. Addresses live in local config, not in git | About 72 route requests/day. Free on TomTom and also within Google's free tier |
| Voice | Google Assistant speakers in the house; interested in local transcription (Parakeet) | Existing Google speakers cover voice for Hue, Nest and Sonos now. Local voice stays Stretch, starting with a push-to-talk button |
| GitHub | Private remotes | Local commits and `origin` set; remote repos not yet created |
| Hue | Bridge BSB002, firmware API 1.78; 3 rooms, 7 lights (2026-12-01) | Paired; adapter verified on the real bridge |
| Smart plugs | Two plugs in Google Home: "Closet", linked via Smart Life (Tuya), and a Gosund (also Tuya-based) that is offline (2026-12-01) | No direct adapter. Plugs come through Home Assistant's Tuya integration (v2); simulated until then |

Still open: calendar provider, visual concept, feature approval, Nest model, Bluetooth device details, home starting point for routes.

---

## Sources

- [Google Maps Platform pricing](https://developers.google.com/maps/billing-and-pricing/pricing)
- [Google Maps Platform pricing categories](https://developers.google.com/maps/billing-and-pricing/pricing-categories)
- [TomTom pricing](https://developer.tomtom.com/pricing)
- [TomTom FAQ](https://developer.tomtom.com/platform/documentation/faqs)
- [HERE plans](https://developers.here.com/plans)
- [Mapbox pricing](https://www.mapbox.com/pricing/)
- [Mapbox GL JS pricing guide](https://docs.mapbox.com/mapbox-gl-js/guides/pricing)
- [Spotify: Update on Developer Access and Platform Security (2026-02-06)](https://developer.spotify.com/blog/2026-02-06-update-on-developer-access-and-platform-security)
- [Spotify: February 2026 Web API migration guide](https://developer.spotify.com/documentation/web-api/tutorials/february-2026-migration-guide)
- [TechCrunch on the Spotify developer mode change](https://techcrunch.com/2026/02/06/spotify-changes-developer-mode-api-to-require-premium-accounts-limits-test-users/)
