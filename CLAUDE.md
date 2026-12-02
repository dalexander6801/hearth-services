# Working on Hearth services

## The contract

The records in `src/Hearth.Domain/HomeState.cs` are the wire format. `hearth-ui/src/api/types.ts`
mirrors them one for one, and lists the hub methods and REST commands. Change both repos
together. `tests/Hearth.Api.Tests` pins the JSON shape; update it with any contract change.

## Integrations

- Every integration writes its slice into `StateStore` and reports its health to
  `IntegrationRegistry`. Commands go through the ports in `src/Hearth.Application/Ports.cs`.
- Each integration has a simulated provider. `AddHearthInfrastructure` picks the real adapter only
  when its settings are present, so the app always starts with a complete home. Keep it that way
  when adding one.
- Keep vendor JSON mapping in a pure, `internal` mapper with fixture tests, separate from the
  HTTP and background-loop code.
- Report health under `Integrations.*` (`src/Hearth.Application/Integrations.cs`), the same entry
  for the real adapter and its simulated stand-in.
- Rules both providers share (target range, brightness, volume, playback position) live on the
  Domain records as constants and methods, which don't serialize. Never as instance properties.
- Background loops and routines catch with `when (ex.IsRecoverable(token))`: any failure except
  the caller's own cancellation is logged and survived. An escaping exception stops the host.
- Secrets come from environment variables (`deploy/.env.example` lists them). Never put keys,
  tokens, home addresses or real names in the repo, in tests, or in log messages.

## Checks

```powershell
dotnet build Hearth.slnx
dotnet test
```

Warnings are errors. The tests make no network calls.
