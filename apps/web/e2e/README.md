# Web smoke tests (Playwright, read-only)
Run: `npm run e2e` from `apps/web` (uses installed Google Chrome; no browser download).
Env vars: `E2E_USER`, `E2E_PASSWORD` (tests skip when unset; never commit them).
Servers: start API and web first with `scripts/dev-up.ps1` (web on http://localhost:4200).
Reports: `playwright-report/` and `test-results/` (git-ignored).
Specs only read data; login uses the real form.
