# YapiMarket API (ASP.NET Core, .NET 10)

Solution: `YapiMarket.slnx`. Contract: `docs/contracts/openapi.yaml` (approved 0.3.0 for ERP-005).

## Projects

| Project | Purpose |
|---|---|
| `src/YapiMarket.Domain` | Entities, value objects, invariants. No dependencies. |
| `src/YapiMarket.Application` | Use cases/queries, DTOs, interfaces. |
| `src/YapiMarket.Infrastructure` | DbContext, EF Core mappings, migrations, seed data, repository/query implementations agreed with the API layer. |
| `src/YapiMarket.Api` | HTTP endpoints, auth, ProblemDetails, OpenAPI. Startup project for dotnet-ef. |
| `tests/YapiMarket.UnitTests` | Domain/application unit tests. |
| `tests/YapiMarket.IntegrationTests` | API + LocalDB integration tests (ADR-016). |
| `tests/YapiMarket.Infrastructure.Tests` | EF mapping and migration tests. |
| `tests/YapiMarket.TestSupport` | LocalDB database lifecycle and seed helpers shared by test projects (no test-framework types). |
| `Directory.Build.props`, `Directory.Packages.props`, `YapiMarket.slnx`, repo-root `global.json`, `dotnet-tools.json` | lead | Shared build configuration and central package versions. |

## Commands (from `apps/api`)
- Build: `dotnet build YapiMarket.slnx`
- Tests: `dotnet test YapiMarket.slnx`
- EF tool (repo-local): `dotnet tool run dotnet-ef ...` — creating migration files is allowed; applying them (`database update`) is a deliberate operator action.

## Local development setup
1. LocalDB: `(localdb)\MSSQLLocalDB` (SQL Server 2025). On NVMe disks reporting > 4 KB physical sectors, SQL Server needs Microsoft's `ForcedPhysicalSectorSizeInBytes = * 4095` registry workaround plus a reboot (see `the project notes`, 2026-10-30).
2. JWT settings (never committed), from `apps/api`:
   `dotnet user-secrets --project src/YapiMarket.Api set "Auth:Jwt:Issuer" "yapimarket-dev"`
   `dotnet user-secrets --project src/YapiMarket.Api set "Auth:Jwt:Audience" "yapimarket-dev"`
   Signing keys (ADR-038 D2; HS256 with `kid`; the old `Auth:Jwt:SigningKey` setting no longer exists):
   `$k = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))`
   `dotnet user-secrets --project src/YapiMarket.Api set "Auth:Jwt:Keys:0:Kid" "k1"`
   `dotnet user-secrets --project src/YapiMarket.Api set "Auth:Jwt:Keys:0:Key" $k`
   `dotnet user-secrets --project src/YapiMarket.Api set "Auth:Jwt:Keys:0:Active" "true"`
   Exactly one key must be active; each key is base64 of ≥ 32 random bytes. Rotation: add `Keys:1:*`, switch `Active`, remove the old key after 15 minutes. Environment variables (`Auth__Jwt__Keys__0__Key`, ...) work too. The API refuses to start with missing, short, non-base64 or ambiguous keys.
   Outside Development also set `DataProtection:KeysPath` to a directory outside the repository (restrict it with file permissions to the service account); startup fails without it. The key ring is always encrypted at rest outside Development (ADR-038 P3R F2): a configured certificate wins on every OS (`DataProtection:Certificate:Path` + `DataProtection:Certificate:Password` from user-secrets/environment, or `DataProtection:Certificate:Thumbprint` + `DataProtection:Certificate:StoreLocation`); otherwise Windows uses DPAPI for the current (service) account; a non-Windows host without a certificate fails startup.
   In Development a configured `KeysPath` without a certificate stores the key ring unencrypted (acceptable for local development only). When the protection certificate is rotated, keep the previous certificate available until the key ring has been re-protected, otherwise existing keys can no longer be decrypted (sessions and antiforgery tokens would be invalidated).
   Rate limiting (`RateLimiting:Auth:*`): per client IP and endpoint; `login` and `issueToken` share one credential budget (`PermitLimit`, default 10 per minute in total).
   Non-secret auth settings have defaults in `appsettings.json`: `Auth:Sessions:*`, `Auth:Lockout:*`, `Auth:PasswordHashing:IterationCount`, `RateLimiting:Auth:*`, `Cors:MobileOrigins` / `Cors:DevelopmentOrigins`, `Kestrel:Endpoints:Https:Url` (HTTPS only, default `https://localhost:5001`; for a phone on the LAN override with `Kestrel__Endpoints__Https__Url=https://*:5001` and the ADR-009 dev CA certificate).
3. Developer database (`YapiMarket_Dev`, from `appsettings.Development.json`) — migrate and load demo data with the dev-only command (PowerShell):
   `$env:ASPNETCORE_ENVIRONMENT='Development'; dotnet run --project src/YapiMarket.Api -- --seed-demo`
   It applies pending migrations, seeds the demo catalog only if empty (idempotent), and exits without starting the server. Outside Development it refuses (exit 2) and touches no database. The API never migrates or seeds on normal startup. Running this against `YapiMarket_Dev` changes that database — do it deliberately .
   **RCSI (ADR-011):** the migrations include `EnableReadCommittedSnapshot`, which runs `ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT` outside a transaction and only if it is still OFF. Before applying migrations to any persistent database (dev, test server, production):
   - stop the API and close every other connection to that database (SSMS windows, other tools); otherwise SQL Server waits ~20 s and fails with Msg 5070 and RCSI stays OFF — nothing is force-disconnected;
   - run as an account with `ALTER DATABASE` permission (db_owner);
   - afterwards verify: `SELECT name, is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME();` must return 1.
   Rolling the migration back does NOT turn RCSI off; if it was turned off manually, re-running migrations will not fix it (history) — re-enable it deliberately with the same ALTER statement.
   - A database that EF Core creates itself (`MigrateAsync` on a missing database) already gets RCSI ON from EF's creator; the migration matters for databases created by hand or by a DBA, and is a no-op otherwise.
   - If you deploy with the generated SQL script (`dotnet tool run dotnet-ef migrations script --idempotent …`) instead of `MigrateAsync`, run it with stop-on-error (`sqlcmd -b …`): the history row is a separate `GO` batch, so without stop-on-error a failed ALTER would still be recorded as applied.
   **HTTPS-only guard:** the API refuses to start unless an https address is configured (`Kestrel:Endpoints:Https:Url` in `appsettings.json`), and refuses any http Kestrel endpoint, a non-https `ASPNETCORE_URLS`/`urls`, or `HTTP_PORTS`. Start it from the project directory (`dotnet run --project src/YapiMarket.Api`, or run the dll with `src/YapiMarket.Api` as the working directory) so `appsettings.json` is found.
4. Run the API: `$env:ASPNETCORE_ENVIRONMENT='Development'; dotnet run --project src/YapiMarket.Api`. It listens on HTTPS only and needs the ASP.NET development certificate (not installed/trusted by any tool here — set it up yourself). Startup fails fast if the database is not migrated with RCSI ON (ADR-011) or an auth dependency cannot be resolved. The OpenAPI document is served at `/openapi/v1.json` in Development only. Auth endpoints (contract 0.4.0) are under `/api/v1/auth`. There is no HTTP user-creation endpoint.
5. First Manager (ADR-038 D11 amended — Development only, explicit operator action, already-migrated database):
   `$env:ASPNETCORE_ENVIRONMENT='Development'; dotnet run --project src/YapiMarket.Api -- --create-manager --user-name <name> --display-name "<text>"`
   The password is typed twice at a hidden prompt (never as an argument, environment variable, file or pipe; redirected input is refused). Policy (D12): 10–128 characters, not a common password, must not contain the user name. It refuses an existing user name (no role is ever added to an existing account) and refuses while an active Manager exists. Exit codes: 0 created, 2 wrong environment, 3 bad arguments, 4 redirected input/output, 5 mismatch, 6 policy, 7/8 invalid names, 9 name taken, 10 active Manager exists, 11 database missing/unmigrated, 12 unexpected, 13 aborted. Running it against `YapiMarket_Dev` creates a real account there — do it deliberately. First-Manager bootstrap outside Development is still an open decision.

## Tests
- All: `dotnet test --solution YapiMarket.slnx` (LocalDB tests create and drop throwaway `YapiMarket_Test_*` databases).
- Without a database: `dotnet test --solution YapiMarket.slnx -- --filter-not-trait "Category=LocalDb"`.
- The ADR-034 contract conformance test compares `docs/contracts/openapi.yaml` with the runtime document.

## Package policy
Versions are pinned centrally in `Directory.Packages.props`. Warnings are errors, including NuGet vulnerability warnings; transitive pinning is enabled for security pins. New packages or version changes need maintainer approval.
