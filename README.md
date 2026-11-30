# hearth-services

Backend for Hearth, a wall-mounted smart home touchscreen (Raspberry Pi 5). Normalizes Philips Hue, Spotify, smart plugs, traffic and other integrations into one realtime API for [hearth-ui](../hearth-ui).

**Status:** Phase 1 (planning). No application code yet. See [docs/phase-1-report.md](docs/phase-1-report.md).

## Planned layout

```
src/      .NET 10 solution (Api, Application, Domain, Infrastructure)
tests/    unit and integration tests
deploy/   docker-compose, deploy script
deploy/pi Raspberry Pi provisioning and kiosk units
docs/     plan, architecture decisions
```
