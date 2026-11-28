# Yapı Market ERP

Stock and procurement ERP for a single hardware store (hırdavat / yapı market). It separates **sales-shelf** stock from **back-warehouse** stock and automates the work between them: shelf replenishment, procurement requests, purchase orders and goods receipt. Sales are simulated (no payment, POS or invoicing).

- **Web** (Angular): full back-office for managers, purchasing, warehouse, shelf and sales staff.
- **Mobile** (Ionic + Capacitor, iOS/Android): fast shop-floor lookups, shelf counts and receiving, by numeric product number.
- **One backend** (ASP.NET Core + SQL Server) is the single source of truth for both clients.

The product UI is in Turkish. Code and the API contract are in English.

> Status: active development, pre-release. Code comments cite internal decision records as `ADR-nnn`; those records are not published in this repository.

## User guide (Turkish)

[`docs/guide/KULLANIM_KILAVUZU.md`](docs/guide/KULLANIM_KILAVUZU.md): role-based walkthrough of the web and mobile apps with screenshots.



## AI-assisted development

How AI agents and skills were used: [`docs/AI_USAGE.md`](docs/AI_USAGE.md).

## Repository layout

| Path | What |
|---|---|
| `apps/api` | ASP.NET Core Web API (.NET 10), domain/application/infrastructure layers, EF Core migrations, tests |
| `apps/web` | Angular back-office web app |
| `apps/mobile` | Ionic Angular + Capacitor mobile app (`ios/` platform included) |
| `apps/admin` | Small admin app used by the vendor support desk |
| `packages/shared-client` | TypeScript client types generated from the OpenAPI contract |
| `docs/contracts` | OpenAPI contract (source of truth for the API) |
| `ops/db` | Database operations scripts |
| `scripts` | Developer helper scripts (Windows PowerShell) |

## Tech stack

Angular 22 + TypeScript 6 (web, admin, mobile UI), Ionic 9 + Capacitor 8 (mobile), ASP.NET Core on .NET 10, EF Core 10 with SQL Server, ASP.NET Core Identity with cookie sessions (web) and JWT (mobile), OpenAPI-first contract, xUnit v3 and Playwright for tests. Exact versions: the `package.json` files and `apps/api/Directory.Packages.props`.

## Getting started (development)

Requirements: .NET SDK from `global.json`, Node.js 22+ (24 LTS recommended), SQL Server LocalDB (Windows) or another SQL Server instance.

1. **API**: follow `apps/api/README.md` (user-secrets for JWT keys, database migration, demo data with `--seed-demo`, first manager with `--create-manager`). Secrets are never committed; use user-secrets or environment variables.
2. **Web**: `cd apps/web && npm ci && npm start` (http://localhost:4200, proxies to the API).
3. **Mobile**: `cd apps/mobile && npm ci`; copy `src/environments/environment.device.ts.example` and set `apiBaseUrl` to your HTTPS API address. See `apps/mobile/README.md`.
4. **Tests**: API `dotnet test --solution apps/api/YapiMarket.slnx`; web/mobile `npm test` in each app.

On Windows, `scripts/dev-up.ps1` starts the API and web servers.

## Security

Do not open public issues for vulnerabilities; contact the maintainer privately. The repository contains no credentials: connection strings, signing keys and certificates live in user-secrets, environment variables or local files that are git-ignored.

## License

[MIT](LICENSE)
