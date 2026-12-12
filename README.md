# hearth-services

The backend for Hearth, a wall-mounted smart home panel (Raspberry Pi 5). It gathers lights, plugs, music, weather, traffic, calendars, news, thermostat and the front door into one live picture of the house, and pushes every change to [hearth-ui](../hearth-ui).

The plan, feature list and decisions are in [docs/phase-1-report.md](docs/phase-1-report.md).

## Running it

```powershell
dotnet run --project src/Hearth.Api --launch-profile http
```

It listens on http://localhost:5210. With nothing configured, every integration except weather runs on simulated data, so the panel has a full house to show. API reference (development only): http://localhost:5210/scalar.

## What is real and what is simulated

| Integration | State | To switch on the real one |
|---|---|---|
| Weather | **Real** (Open-Meteo, no key). Falls back to a stand-in forecast with no network. | Nothing. Set `Weather:Provider` to `simulated` to turn the network call off. |
| Philips Hue | **Real** (API v2 + event stream, directly to the bridge on the LAN), checked against a bridge. Simulated when not paired. The bridge certificate is pinned by its SHA-256; without the pin Hue shows as Degraded. | Run `deploy/hue-pair.ps1 -Bridge <ip>` and press the link button; it stores the address, key and certificate fingerprint |
| Traffic | **Real** (TomTom Routing, every 5 minutes inside the commute window), checked with a key. Simulated until set up. | `TomTom:ApiKey` and the start and destination coordinates (`deploy/set-secret.ps1` on a PC, `/opt/hearth/.env` on the Pi) |
| Spotify | **Real** (Web API, polled each second while playing), checked against an account for the player. The music browser (library, search, choosing what plays), shuffle, repeat, seek and queue follow Spotify's reference pages and are not yet checked against an account. Simulated, with a made-up library, when not signed in. | Run `deploy/spotify-auth.ps1` once (needs `Spotify:ClientId`); repeat every six months |
| Bluetooth speakers | Simulated on a PC (two demo speakers). **Real on the Pi**: the API pairs and connects speakers through BlueZ on the host's system bus and keeps the pairing, and the kiosk browser is a Spotify speaker called "Hearth panel" (the Web Playback SDK) whose sound PipeWire sends to the connected speaker. Running on the Pi against its BlueZ, and pairing has been tried with a real speaker. | Nothing on a PC. On the Pi, `deploy/docker-compose.yml` sets `Bluetooth__Enabled`; Spotify Premium and a sign-in from `deploy/spotify-auth.ps1` with the playback permissions (see [Deploying to the Pi](#deploying-to-the-pi)) |
| Nest thermostat | **Real** (Google Smart Device Management API, directly, no Home Assistant; read once a minute), checked against a thermostat. Simulated until set up. | A Google Device Access project and OAuth client (steps in [deploy/.env.example](deploy/.env.example)), then run `deploy/nest-auth.ps1 -ProjectId <id> -ClientId <id>` once |
| Smart plugs | **Real through Home Assistant** (its Tuya integration, i.e. Smart Life): every Tuya outlet, with its power reading where the plug has one; on/off with `switch.turn_on`/`turn_off`. Live over Home Assistant's WebSocket API. Built from Home Assistant's documentation; not yet tried against a real Home Assistant. Simulated until set up. | Home Assistant on the Pi (the `homeassistant` service in `deploy/docker-compose.yml`) with the Tuya integration, and `HomeAssistant__Token`. Steps in [deploy/.env.example](deploy/.env.example) |
| Ring | **Real through Home Assistant** (its Ring integration), over the same connection: the doorbell's last press or motion, and a still of its latest recording (Ring Protect keeps the recordings; without it there is no picture). The last press or motion comes from the doorbell's event entities, or from its last-activity sensor when those have not fired since Home Assistant started. The Cameras screen shows every Ring camera the same way, and watches one live: WebRTC from Ring straight to the panel's browser, with Hearth passing the offer, answer and network candidates between the panel and Home Assistant (`camera/webrtc/*` on the WebSocket) so Home Assistant's token stays on the server. Live view stops after five minutes, or when the screen changes. Stills and last events checked against a real Home Assistant with a doorbell and four cameras; live view not yet. Stand-in cameras without pictures or live view until set up. | As for the plugs, plus the Ring integration in Home Assistant |
| Tesla | **Real through Home Assistant** (its Tesla Fleet integration, or Teslemetry), over the same connection: battery, range, charging, climate, seat and wheel heaters, doors, windows, sentry, media and the car's buttons (wake, lights, horn, HomeLink and so on), on the Car screen. Commands are Home Assistant service calls over the WebSocket; a refusal (an unpaired virtual key, a sleeping car) shows on the Car screen. Reading checked against a real Home Assistant with a Model 3; commands not yet. The Car screen is hidden without a car. A stand-in car until set up. | As for the plugs, plus the Tesla Fleet integration and the car's virtual key. Steps in [deploy/.env.example](deploy/.env.example) |
| Calendar | **Real** (any number of calendars, each from its private iCal address: Google, Outlook, iCloud or anything else that publishes one; read every 10 minutes). Repeating events are expanded with their skipped and moved days, cancelled ones left out, times without a zone and all-day events placed at the home (`Home:TimeZone`); the place is the event's note. Today and the week ahead, all calendars merged in order, an event on two calendars shown once. Each calendar has its own colour on the panel. A calendar that fails keeps its last events and makes Calendar Degraded. Checked against two of Google's public calendars (one by its webcal address); not yet with a private address, which Google serves the same way. Demo events on two made-up calendars until set up. | `deploy/add-calendar.ps1 -Name Family` for each calendar (it asks for the address without showing it; `-List` and `-Remove` too), then `deploy/push-env.ps1`. Steps in [deploy/.env.example](deploy/.env.example) |
| News | **Real** (RSS and Atom feeds, read every 15 minutes; no key). `appsettings.json` lists BBC News's top stories and world feeds; each headline keeps its title, summary, time and picture, newest first, at most 20, each story once. No links reach the panel. A feed that fails keeps its last headlines and makes News Degraded. Checked against BBC's live feeds. Made-up headlines from "Demo news" when no feed is set. | Nothing. Change the feeds under `News:Feeds` (a name and an https address each); set `News:Provider` to `simulated` to turn the network call off |
| Apple Health | **Real through Home Assistant**: the Health Auto Export app (Premium) on each iPhone sends Apple Health into Home Assistant as `hae.<automation>_<metric>` entities, which Hearth reads over the same connection. Today follows each sync. The week behind it comes from the days each phone posts itself (a second, REST API automation to port 8091 with its person's key, from deploy/health-feed-key.ps1), and otherwise from Home Assistant's history every 15 minutes, which only knows when a reading arrived. Workouts don't come this way (Health Auto Export doesn't send them to Home Assistant). Two made-up people while nobody is set. | `Health:People:<n>:Name` and `Health:People:<n>:AppleHealth` (the automation's name), optionally `Health:People:<n>:FeedKey`, and the automation on each phone (steps in [deploy/.env.example](deploy/.env.example)) |
| Strava | **Real** (each person's last two weeks of activities, read every 15 minutes), following Strava's API reference; not yet checked against an account. A refresh token Strava replaces is kept in `Strava:TokenFile`. | A Strava API application (`Strava:ClientId`, `Strava:ClientSecret`), then `deploy/strava-auth.ps1 -Person <n>` once per person |

Settings are ordinary .NET configuration: `appsettings.json` for the non-secret defaults, environment variables for everything else (`Hue__AppKey=...`). [deploy/.env.example](deploy/.env.example) lists them. On a development PC, secrets can also go in .NET user secrets (`dotnet user-secrets --project src/Hearth.Api`), which live in your profile rather than the repo; the API reads them when it runs in Development, and the tests never do.

The sign-in scripts ask for no more than the backend uses. `spotify-auth.ps1` requests `user-read-playback-state` and `user-modify-playback-state` for the player; `playlist-read-private`, `playlist-read-collaborative`, `user-library-read` and `user-read-recently-played` for the music browser; and `streaming`, `user-read-email` and `user-read-private` for the panel's own speaker, which the Web Playback SDK requires. A refresh token keeps the scopes it was approved with, so a sign-in made before the browser existed needs the script run again: until then the player works, browsing answers "Run deploy/spotify-auth.ps1 again to allow browsing", and the health screen shows Spotify as Degraded with the same words.

**The music browser** (the Music screen's Library and Search) reads through `GET /api/media/library`, `/api/media/collections/{uri}` and `/api/media/search?q=`, and keeps each answer for two to five minutes so browsing stays well inside Spotify's rate limit. Spotify's February 2026 rules for Development-mode apps ([changelog](https://developer.spotify.com/documentation/web-api/references/changes/february-2026)) shape it: search returns at most 10 of each kind; a playlist's songs are listed only when you made it or collaborate on it (others still play, from the top); an artist opens to its albums, since top tracks are gone; and Liked Songs, which has no context Spotify reliably plays, plays as its 50 newest songs. Music chosen while nothing plays starts on the speaker that played last, or else on the panel's own speaker ("Hearth panel"; `Spotify__PanelDeviceName` changes the name it looks for).

The commute card only appears inside the commute window (weekdays 6 to 9 a.m. by default). Set `Commute:AlwaysActive` to `true` to see it at other times.

## How it fits together

```
src/
  Hearth.Domain/          HomeState and its slices: the wire contract
  Hearth.Application/     StateStore, ports, routines, timers, commute window, weather wording
  Hearth.Infrastructure/  one folder per integration, plus Simulated/
  Hearth.Api/             REST commands, the SignalR hub, composition
tests/                    Application, Infrastructure (mapper fixtures), Api (contract, in memory)
deploy/                   docker-compose, deploy.ps1, Pi provisioning and kiosk unit
```

- **State.** `StateStore` holds one immutable `HomeState`. Integrations update their slice; the store raises an event per changed slice.
- **Realtime.** Panels connect to the SignalR hub at `/hub/home`, call `GetState` once, then receive `SliceChanged(name, value)` pushes.
- **Map tiles.** `GET /api/map/tiles/{base|traffic}/{z}/{x}/{y}.png` fetches TomTom tiles for the Traffic screen and caches them (a day for the base map, a minute for traffic), so the key never reaches the browser.
- **Camera live view.** The hub's `GetLiveConfig`, `WatchLive` (a stream of the camera side's signals; disposing it ends the session in Home Assistant) and `AddLiveCandidate` set it up; hearth-ui's `src/state/live.ts` is the browser's side. At most three live views at once.
- **Door snapshot.** `GET /api/door/snapshot` serves the doorbell camera's still, fetched from Home Assistant's camera proxy and kept a minute, so Home Assistant's token never reaches the browser. `DoorState.snapshotUrl` points here, with a `?v=` that changes when the recording does; 404 when there is no camera or no recording.
- **Home Assistant.** One connection (`src/Hearth.Infrastructure/HomeAssistant`) signs in over the WebSocket API, loads the entity and device registries and every state, then follows `state_changed` events (and reloads the registries when an integration adds or removes entities), reconnecting with a growing pause. The plugs, the doorbell and the car read from it. Plug commands go over the REST API; car commands are `call_service` messages on the WebSocket, so Home Assistant's own error comes back with them.
- **Commands.** `POST /api/...` returns 204. The result arrives as a push, the same way a change from a wall switch would.
- **Routines.** A routine is a named list of actions. Four built-in ones (Good morning, Leaving, All off, Goodnight) are followed by those in `Routines:Items` in `appsettings.json` (Dinner, Movie, Relax), which name Hue rooms and scenes as the Hue app shows them. A room or scene that doesn't exist is skipped, and one integration failing does not stop the rest.

The API has no authentication yet. It is meant to listen on localhost behind the panel's own web server; do not expose port 5210 to the network.

## Checks

```powershell
dotnet build Hearth.slnx
dotnet test
```

## Deploying to the Pi

`deploy/pi/provision.sh` sets up a Raspberry Pi OS install (Cage, Chromium, Docker from Docker's signed apt repository, daily unattended security upgrades, the kiosk service). `deploy/deploy.ps1 -PiHost hearth.local` then ships both repos, rebuilds the containers on fresh base images (`docker compose build --pull`) and restarts the panel. `deploy/push-env.ps1` copies the PC's user secrets to `/opt/hearth/.env` on the Pi, which is mode 600 from the moment it is written. The API container runs as a non-root user with no capabilities, and both containers have `no-new-privileges` (memory limits too, where the kernel's memory cgroup is on).

In this order, the first time:

1. Copy the Pi files over and provision: `scp -r deploy/pi/provision.sh deploy/pi/hearth-kiosk.service deploy/pi/kiosk-extension hearth-pi:~/`, then `ssh -t hearth-pi "bash provision.sh"`. Safe to run again later.
2. Reboot the Pi (`ssh hearth-pi sudo reboot`). On the desktop edition this hands the screen from the desktop to the kiosk; deploying first would start the kiosk while the desktop still has the screen.
3. `deploy/push-env.ps1` if the Pi has no `/opt/hearth/.env` yet, then `deploy/deploy.ps1`.

**Playing Spotify through Bluetooth speakers.** The panel is a Spotify speaker of its own, **Hearth panel**: the kiosk browser plays Spotify with Spotify’s Web Playback SDK (hearth-ui’s `panelSpeaker.ts`, started by `?speaker` in the kiosk’s address), taking an access token from `GET /api/media/player-token`. It needs Spotify Premium, Widevine (Raspberry Pi OS’s Chromium downloads it; provision.sh installs `libwidevinecdm0` as a fallback) and a sign-in that includes the playback permissions (`deploy/spotify-auth.ps1`; the health screen says when it lacks them). Its sound goes through the kiosk session’s PipeWire, which provision.sh lets handle Bluetooth (A2DP source only). provision.sh also gives the container’s uid 1654 a locked account: the system bus refuses a connection from a uid with no account. On the panel’s Music screen, pair a speaker under Bluetooth (put it in pairing mode, tap **Find speakers**, then **Pair**) and choose **Hearth panel** under Play on. The panel plays through one speaker at a time and reconnects the last one when it comes back in range, after a restart too (it remembers which, by address only, in `/opt/hearth/data/bluetooth.json`). A speaker disconnected on the panel stays disconnected until it is chosen again. (Until December 2026 this was go-librespot playing into bluez-alsa; Spotify stopped giving audio to unofficial players, and provision.sh switches both off.)

**The neighborhood's website.** Set `Panel__NeighborhoodUrl` in `/opt/hearth/.env` to an https address and the rail gets a **Neighbors** button. The site refuses to be framed, so the kiosk browser opens it in a tab of its own over the panel, which keeps running underneath. A small extension (`deploy/pi/kiosk-extension`, loaded by the kiosk unit) adds a **Panel** button to come back, a touch keyboard for any field, and a return to the panel after two minutes without a touch. Sign in once on the panel; the kiosk browser keeps the sign-in, and the extension opens the site unseen every three days so it is not signed out for being unused. The button only shows in the kiosk browser, since no other browser could come back.

**No screen attached.** The kiosk waits for a connected display before it starts Cage and Chromium (with none, they never show the page and keep a CPU core busy). Plug the screen in and the panel appears within a few seconds. Kiosk errors go to `journalctl -u hearth-kiosk`.
