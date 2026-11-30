# hearth-services

The backend for Hearth, a wall-mounted smart home panel (Raspberry Pi 5). It gathers lights, plugs, music, weather, traffic, calendar, thermostat and the front door into one live picture of the house, and pushes every change to [hearth-ui](../hearth-ui).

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
| Philips Hue | Adapter written (API v2 + event stream), **not yet run against a bridge**. Simulated by default. | `Hue:BridgeAddress`, `Hue:AppKey` |
| Traffic | TomTom adapter written, **not yet run with a key**. Simulated by default. | `TomTom:ApiKey`, origin and destination coordinates |
| Spotify | Simulated. The real adapter follows a check of what Spotify's API currently allows. | n/a |
| Smart plugs | Simulated, until the plug brand is chosen. | n/a |
| Calendar, Nest, Ring | Simulated. Nest and Ring arrive through Home Assistant. | n/a |

Settings are ordinary .NET configuration: `appsettings.json` for the non-secret defaults, environment variables for everything else (`Hue__AppKey=...`). [deploy/.env.example](deploy/.env.example) lists them.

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
- **Commands.** `POST /api/...` returns 204. The result arrives as a push, the same way a change from a wall switch would.
- **Routines.** A routine is a named list of actions (`Routines:Items` in configuration; four defaults otherwise). One integration failing does not stop the rest.

The API has no authentication yet. It is meant to listen on localhost behind the panel's own web server; do not expose port 5210 to the network.

## Checks

```powershell
dotnet build Hearth.slnx
dotnet test
```

## Deploying to the Pi

`deploy/pi/provision.sh` sets up a fresh Raspberry Pi OS Lite install (Cage, Chromium, Docker, the kiosk service). `deploy/deploy.ps1 -PiHost hearth.local` then ships both repos and restarts the panel. These scripts have not been run on a Pi yet.
