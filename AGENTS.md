# AGENTS.md — PoMode

PoMode is a Profile 1 .NET 10 Blazor WebAssembly + Minimal API music-analysis app. Live: https://app-pomode2.azurewebsites.net (`/diag`). Full conventions, shell specs, and Azure details live in [`docs/AGENTS_REFERENCE.md`](docs/AGENTS_REFERENCE.md).

## Core Rules
- **Ownership**: This repo owns every file; zero cross-repo code references and no UNITE framework. Shared Azure services live only in `PoShared` (`kv-poshared2`, `poappideinsights8f9c9a4e`).
- **Git**: Work on `master` only; rebase before committing (`git fetch origin && git rebase --autostash origin/master`); stage explicit paths only.
- **Stack**: `PoMode.slnx`, `global.json` (.NET 10.0.400), `.editorconfig`, `Directory.Build.props` (`Nullable=enable`, `TreatWarningsAsErrors=true`), feature-module endpoints, Serilog, health checks, and Radzen Blazor ONLY for all interactive UI controls (Radzen CSS loaded first in `index.html`).
- **Auth**: No sign-in — guest cookie sessions with three-letter initials only (`initials:ABC`). Never re-add Entra/OAuth login gates.
- **Storage**: Use real Azure Storage (`Jobs:Storage:AccountUri` + `DefaultAzureCredential`) in Azure and Development, or `Jobs:Storage:Mode=FileSystem` for offline tests. Local storage emulators are strictly forbidden and refused at startup.
- **Layout & `/diag`**: Sticky header (`PoMode` top-left, initials + settings top-right), `vYYMMDD` bottom-right (in-flow below content on mobile), zero horizontal scroll at 390px. `/diag` and `/api/diag` probe every configured service.
- **Test Caps**: Unit <= 100, Integration <= 50, E2EAPI <= 25, E2EUI <= 25 (`scripts/test-caps.ps1`). Never mock data in Production.
- **Agent Rules**: Only run tests related to recently changed functionality — never run ALL tests. Always ask 3 follow-up questions on the work just done. Any answer over 100 words must include a simple TL;DR of 20 words or less.

## Commands
```powershell
dotnet run --project src/PoMode.Api # restart after changes
dotnet format PoMode.slnx --verify-no-changes
dotnet build PoMode.slnx -c Release
dotnet test tests/PoMode.Unit
dotnet test tests/PoMode.Integration
dotnet test tests/PoMode.E2EAPI
pwsh scripts/test-caps.ps1 -Configuration Release
```
