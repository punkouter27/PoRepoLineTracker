# AGENTS.md — PoRepoLineTracker

Self-hosted GitHub repository analytics app (.NET 10 ASP.NET Core minimal APIs + trimmed Blazor WebAssembly + Radzen.Blazor + Azure Table Storage).

## Key Rules

- **Ownership & Isolation:** This repo owns all of its code. Never reference or copy code from sibling repos. Only Azure services in `PoShared` (`kv-poshared2`, Application Insights) are shared.
- **Git:** Work directly on `master`. Stage only touched files. Never push unless asked.
- **Stack & Build:** `PoRepoLineTracker.slnx`, `global.json`, `.editorconfig`, `Directory.Build.props` (`Nullable=enable`, `TreatWarningsAsErrors=true`), central packages in `Directory.Packages.props`. Fix every warning and NuGet advisory immediately.
- **UI & Shell:** Use Radzen components only (no raw `<button>`, `<input>`, `<select>`, `<textarea>` in `.razor`), with Radzen CSS loaded first. Title top-left, email top-right, `vYYMMDD` badge bottom-right in-flow, zero horizontal overflow at `390px`.
- **Auth:** GitHub OAuth sign-in only. `/login` renders only the title and one "Sign in with GitHub" button with no navigation when signed out.
- **Diagnostics:** `/diag` (`GET /api/diag`) probes server API, Azure Table Storage, Key Vault, GitHub API, GitHub OAuth sign-in, and Telemetry export.
- **Storage:** Always use real Azure Table Storage (`AzureTableStorage:ServiceUrl` + `DefaultAzureCredential`). Local storage emulators are forbidden and refused at startup.
- **Tests:** Keep counts within caps (Unit ≤ 100, Integration ≤ 50, E2E API ≤ 25, E2E UI ≤ 25).
- **Agent rules:** Only run tests related to recently changed functionality — never run ALL tests. Always ask 3 follow-up questions on the work just done. Any answer over 100 words must include a simple TL;DR of 20 words or less.

## Quick Commands

```powershell
dotnet format PoRepoLineTracker.slnx --verify-no-changes
dotnet build PoRepoLineTracker.slnx -c Release
dotnet test tests/PoRepoLineTracker.Unit --filter <changed> -c Release --no-build
```

## Full Documentation

- [docs/AGENTS_REFERENCE.md](docs/AGENTS_REFERENCE.md) · [docs/spec.md](docs/spec.md) · [docs/testing.md](docs/testing.md)
