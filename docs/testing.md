# Tests

Four tiers (kept within caps: Unit ≤ 100, Integration ≤ 50, E2E API ≤ 25, E2E UI ≤ 25):

| Tier | What | Where it runs |
| --- | --- | --- |
| `PoRepoLineTracker.Unit` | Pure logic, no I/O | CI + locally |
| `PoRepoLineTracker.Integration` | API and storage behaviour through the ASP.NET host | CI + locally |
| `PoRepoLineTracker.E2EAPI` | API contract against a running host | locally |
| `PoRepoLineTracker.E2EUI` | Playwright browser flows (mobile + desktop) | locally, against the trimmed Release publish (`pwsh scripts/run-e2e.ps1`) |

- **Integration** uses in-memory storage substitutes by default, or real Azure Table Storage when
  `TEST_AZURE_TABLE_STORAGE_SERVICE_URL` / `TEST_AZURE_TABLE_STORAGE_CONNECTION_STRING` is configured. Local storage
  emulators are never used.
- **E2E tiers** SKIP every test, with "No app instance reachable at <url>", when nothing answers at `E2E_BASE_URL`
  (API default http://localhost:5002, UI default https://localhost:5003; the UI tier needs HTTPS because of
  `upgrade-insecure-requests`). E2EUI also skips with "Playwright browser unavailable" until
  `playwright.ps1 install` has run once. A run that "passes" in seconds skipped.

Coverage is configured in [../tests/coverlet.runsettings](../tests/coverlet.runsettings) (Unit tier only) and
collected with `--collect:"XPlat Code Coverage"`. No threshold: it is informational, and CI does not collect it.

Authenticating in Integration/E2E: send `X-Fake-User` (and optionally `X-Fake-Roles`) and `FakeAuthHandler`
authenticates the request. It refuses to start in Production.

```powershell
dotnet test tests/PoRepoLineTracker.Unit
dotnet test tests/PoRepoLineTracker.Integration
# E2E: start the app first, e.g.
#   $env:ASPNETCORE_URLS='https://localhost:7207;http://localhost:7208'; $env:KeyVault__Uri=''
#   dotnet run --project src/PoRepoLineTracker.Api --no-launch-profile
$env:E2E_BASE_URL='http://localhost:7208';  dotnet test tests/PoRepoLineTracker.E2EAPI
$env:E2E_BASE_URL='https://localhost:7207'; dotnet test tests/PoRepoLineTracker.E2EUI
```
