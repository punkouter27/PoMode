# PoMode — Agent Reference

Detailed architecture, conventions, shell/diagnostics contracts, verification matrix, and Azure/CI notes moved from `AGENTS.md`.

## 1. Standard & Repo Ownership

This repo owns every file in it. Nothing here is generated from, synced with, or required to stay identical to another repository. Only Azure resources in the `PoShared` resource group may be shared (`kv-poshared2` Key Vault, `poappideinsights8f9c9a4e` Application Insights, availability test). Code and brains are never shared across repositories. This repo is a Profile 1 .NET Blazor app and does not use UNITE.

### Repo skeleton
- `README.md`, `AGENTS.md` (< 300 words), `docs/AGENTS_REFERENCE.md`
- `PoMode.slnx`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`
- `src/PoMode.Api`, `src/PoMode.Client`, `src/PoMode.Shared`, `src/PoMode.ApiClient`, `src/PoMode.Mobile`
- `tests/PoMode.Unit`, `tests/PoMode.Integration`, `tests/PoMode.E2EAPI`, `tests/PoMode.E2EUI`, `tests/PoMode.TestCommon`
- `infra/main.bicep`, `infra/main.bicepparam`, `infra/modules/*.bicep`
- `scripts/` (helper and verification scripts)
- `.github/workflows/deploy.yml` (the only workflow)

## 2. Architecture

PoMode is a music-analysis app: upload or record a song to detect key and mode, sections, chords, beats, sung melody, and stems, then explain and practise over them. Live: https://app-pomode2.azurewebsites.net

- `PoMode.Api`: hosts the Blazor WASM client (`PoMode.Client`), feature-module Minimal API endpoints (`src/PoMode.Api/Features/`), SignalR hub (`/hubs/analysis`), and background analysis worker.
- `PoMode.Shared`: DTOs, FluentValidation validators (registered explicitly by type in both API and Client for trim safety), source-generated `PoModeJsonContext`, and pure lookup helpers.
- `PoMode.ApiClient`: typed HTTP client shared by Web and Mobile.
- `PoMode.Mobile`: native .NET MAUI client (`net10.0-android`; outside `PoMode.slnx`, built by `scripts/ci-checks.ps1` and CI `mobile` job).

## 3. Page Shell, Layout & Auth

- **No sign-in (initials only)**: guest cookie sessions in every environment; three initials (`Layout/InitialsPrompt.razor`) open the same collection across devices (`initials:ABC`). `FakeAuthHandler` (`X-Fake-User`, `X-Fake-Roles`) is Development/Test only and never registered in Production.
- **Header (`.po-header`, sticky, 56px)**: `PoMode` top-left (`.po-header__title`), route links (bottom nav on phones `<= 640px`), search (`Ctrl+K`), initials button (`#session-initials`), and settings gear (`/settings`) top-right.
- **Version badge (`.po-version`)**: `vYYMMDD` from `Directory.Build.props` `BuildVersion` assembly metadata. Fixed bottom-right above 768px with `.app-main` gutter; static in-flow bottom-right below content and above `.bottom-nav` at `<= 768px`.
- **Radzen Blazor**: Radzen components for every interactive control (including `RadzenUpload` in manual `Auto="false"` mode for tus uploads). Radzen CSS (`material-base.css`, `material-dark-base.css`) loads FIRST in `index.html` before `po-tokens.css`, `pm-tokens.css`, `po-motion.css`, `app.css`, and `PoMode.Client.styles.css`. No `<RadzenTheme>`.
- **Tokens & Accessibility**: colours from `po-tokens.css` (`--po-*`) and `pm-tokens.css`; light/dark follow device; >= 4.5:1 contrast; zero horizontal scroll at `390px`.
- **Developer window**: Tab with nothing focused opens `/po-dev.html`.

## 4. Storage Policy (No Storage Emulator)

- Never use local storage emulators (`UseDevelopmentStorage=true`, `127.0.0.1:10000-10002`, `localhost:10000-10002`, `devstoreaccount1`, or Docker storage emulators). `JobBlobStorage.EnsureNotEmulator` explicitly refuses emulator strings on startup and probe.
- Production and local Development point `Jobs:Storage:AccountUri` to real Azure Storage (`https://stpomode2.blob.core.windows.net`) using `DefaultAzureCredential` (`az login` locally, Managed Identity in Azure).
- Automated tests set `Jobs:Storage:Mode=FileSystem` to stay offline and deterministic.

## 5. Health & Diagnostics (`/diag`)

- `GET /health/live` (dependency-free liveness + `X-Commit` header), `GET /health/ready` (local job storage health check), `GET /health` (plain-text overall `/diag` status, 503 when Unhealthy).
- `GET /api/diag` returns `DiagReportDto` cached for 60s (`DiagReportCache`), probing every configured dependency in parallel: API, Job storage, Blob storage, Key Vault, Application Insights, AcoustID, LRCLIB, Hooktheory, Model download hosts (Hugging Face + jsDelivr), AI interpreters (Ollama / Azure OpenAI), Analysis models, and Push notifications.
- UI route `/diag` ONLY (`System status`). Intentionally disabled services report `Off` (neutral pill, not counted against overall status). Anonymous; never leaks secrets, paths, hosts, or exceptions.
- `GET /api/diag/activity` exposes queue depth, operational guards, interpreter stats, and default execution plan.

## 6. Verification & Test Caps

Caps enforced by `scripts/test-caps.ps1`: Unit <= 100 (98), Integration <= 50 (42), E2EAPI <= 25 (25), E2EUI <= 25 (25).

| Step | Command | Notes |
|---|---|---|
| Format | `dotnet format PoMode.slnx --verify-no-changes` | CI gate |
| Build | `dotnet build PoMode.slnx -c Release` | Warnings are errors |
| Unit | `dotnet test tests/PoMode.Unit` | Pure logic, fast |
| Integration | `dotnet test tests/PoMode.Integration` | In-process host + temp folders, no Docker |
| E2EAPI | `dotnet test tests/PoMode.E2EAPI` | In-process HTTP contract tests |
| E2EUI | `pwsh scripts/run-e2eui.ps1` | Release publish + Playwright Chromium |
| Repo checks | `pwsh scripts/ci-checks.ps1` | Test caps, Bicep compile, Mobile Android build |
| Layout audit | `dotnet run scripts/layout-audit.cs -- capture before` | Screenshots + layout rules at 390px and 1440px |

## 7. CI/CD & Azure

- `.github/workflows/deploy.yml` (sole workflow): push to `master` -> format -> build (Release) -> Unit -> Integration -> publish -> deploy via GitHub OIDC -> verify `/health/live` `X-Commit`; non-blocking `mobile` job builds Android.
- Azure resources: App Service `app-pomode2` (F1 free plan `asp-pomode-f1`), Storage Account `stpomode2` in `PoMode` RG; shared Key Vault `kv-poshared2`, Application Insights `poappideinsights8f9c9a4e`, and availability test in `PoShared` RG.
- Permissions live in `scripts/ensure-azure-access.ps1`. Bicep (`infra/main.bicep`, `infra/main.bicepparam`) is applied manually.
- Hosting limits (App Service F1): 165 MB/day egress and 60 CPU-minutes/day — never run test suites against the live site.

## 8. Working Rules

- Work on `master` only (no extra branches or worktrees). Before committing/pushing: `git fetch origin && git rebase --autostash origin/master`.
- Stage only files you changed; never `git add -A`.
- Kill any running `PoMode.Api` before building (DLL locks).
- Unused `using` directives fail the build (`IDE0005` + `TreatWarningsAsErrors`); delete them.
- Never use `dotnet user-secrets` or store connection strings/secrets in `appsettings*.json`; use `DefaultAzureCredential` + `kv-poshared2`.
- Never mock data in Production (`Fake*` executors are excluded in Production).
