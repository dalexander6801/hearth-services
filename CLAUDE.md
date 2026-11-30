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
- Secrets come from environment variables (`deploy/.env.example` lists them). Never put keys,
  tokens, home addresses or real names in the repo, in tests, or in log messages.

## Checks

```powershell
dotnet build Hearth.slnx
dotnet test
```

Warnings are errors. The tests make no network calls.
