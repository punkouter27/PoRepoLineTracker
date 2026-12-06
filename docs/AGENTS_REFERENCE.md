# PoRepoLineTracker — Agent Reference

Detailed conventions, verification commands, architecture notes, and standing rules extracted from `AGENTS.md`.

## 1. Repository Conventions

- This repo owns every file in it. Nothing is generated from, synced with, or copied from another repository. Only Azure resources in the `PoShared` resource group are shared.
- Stay on `master`. No `CLAUDE.md` files; keep `AGENTS.md` strictly under 300 words.
- Keep `.slnx`, `global.json`, `.editorconfig`, `Directory.Build.props` (`Nullable=enable`, `TreatWarningsAsErrors=true`), and `Directory.Packages.props` clean with zero warnings.
- `.github/workflows/deploy.yml` is the only workflow: format check → Release build → Unit tests → Integration tests → publish → deploy → verify `/health/live` `X-Commit`.

## 2. Page Shell, Auth & Diagnostics

- **Header (`.po-header`, 56px sticky):** App title top-left (`.po-header__title`), email top-right (`.po-header__email`, truncated cleanly at 390px) + Settings gear when signed in, or `Sign in` link when signed out.
- **Version badge (`.po-version`):** Bottom-right showing `vYYMMDD` (`AssemblyMetadata` `BuildVersion` from `Directory.Build.props`), rendered in-flow below content so it never overlaps on mobile.
- **Radzen components only:** Use Radzen controls (`RadzenButton`, `RadzenTextBox`, `RadzenDropDown`, etc.) with Radzen CSS loaded before app stylesheets (`po-tokens.css`, `app.css`, `po-motion.css`).
- **GitHub sign-in (`/login`):** Uses `BareLayout` with `PoHeader SignInPage="true"` and renders only the title and one "Sign in with GitHub" button (no navigation when signed out).
- **Diagnostics (`/diag` & `GET /api/diag`):** Anonymous, title/h1 "System status". Probes API (`server`), Data (`azure-table-storage`), and Services (`key-vault`, `github-api`, `github-sign-in`, `telemetry`) via shared `HealthCheckService` (60 s cache in `CachedHealthCheckService`). Unconfigured optional dependencies report `Off`.

## 3. Azure Storage & Infrastructure

- **Real Azure Table Storage only:** Local development (`appsettings.Development.json`) and production both connect to real Azure Table Storage (`https://stporepolinetracker2.table.core.windows.net/`) via `DefaultAzureCredential`. Local storage emulators are explicitly refused by `InfrastructureServiceExtensions.CreateTableServiceClient`.
- **Shared resources:** Key Vault (`kv-poshared2`) and Application Insights (`poappideinsights8f9c9a4e`) live in `PoShared` (`infra/main.bicepparam`).
- **Hosting:** App Service F1 (`app-porepolinetracker2`, `asp-porepolinetracker-f1`, West US 2). Never run test suites against the live site.

## 4. Architecture

- **API (`src/PoRepoLineTracker.Api`):** ASP.NET Core 10 minimal APIs organized by vertical slices (`Features/<Slice>/`), mapped via `ApiEndpointExtensions.MapApiEndpoints`. Middleware order in `Program.cs` is load-bearing: static files → `ApiNotFoundMiddleware` → authentication → authorization → rate limiting → `ProductionAuthEnforcementMiddleware` → `AntiforgeryMiddleware`.
- **Analysis pipeline:** `AnalysisQueue` (channel + two workers) clones/fetches via the `git` CLI (`GitClient` + `GitObjectReader`), counts lines with `SourceLineCounter` + `FileIgnoreFilter` + `CommentSyntax`, stores snapshots in `RepositoryDataService`, and pushes progress over SignalR (`/hubs/analysis`).
- **Client (`src/PoRepoLineTracker.Client`):** Trimmed Blazor WebAssembly + Radzen.Blazor. All wire types are registered in `AppJsonSerializerContext`.
- **Single sources of truth:** `RepositoryTotals`, `CommitStreaks`, `RepositoryOwnership`, `ConfigKeys`, `AppRoutes`.

## 5. Verification Commands

```powershell
dotnet format PoRepoLineTracker.slnx --verify-no-changes
dotnet build PoRepoLineTracker.slnx -c Release
dotnet test tests/PoRepoLineTracker.Unit -c Release --no-build
dotnet test tests/PoRepoLineTracker.Integration -c Release --no-build
pwsh scripts/run-e2e.ps1
```

- **Local dependencies:** `docker compose up -d` starts Jaeger (OTLP UI at http://localhost:16686). Ensure `az login` for Key Vault and real Azure Table Storage.
- **Dev auth:** Send `X-Fake-User: <guid>` (Development/Test only) or visit `/auth/login?dev=true`. Writes require antiforgery token (`/api/antiforgery/token` + `X-CSRF-TOKEN`).
- **Integration tests:** Use in-memory substitutes by default, or real Azure Table Storage when `TEST_AZURE_TABLE_STORAGE_SERVICE_URL` / `TEST_AZURE_TABLE_STORAGE_CONNECTION_STRING` is set.
- **Test caps:** Unit ≤ 100, Integration ≤ 50, E2E API ≤ 25, E2E UI ≤ 25.

## 6. Working Rules

- Prefer minimal, root-cause fixes; avoid unnecessary abstractions or dependencies.
- Keep `TreatWarningsAsErrors` green (fix NuGet advisories by updating `Directory.Packages.props`, never suppressing).
- Stage only touched files (`git add <paths>`); never `git add -A`.
- This is a .NET Blazor repository (not an Unreal project); do not adopt UNITE contracts or sidecars.
