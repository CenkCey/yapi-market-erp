# AI-assisted development

This project was built with AI assistance: [Claude Code](https://claude.com/claude-code) working as a team of role-specific sub-agents, directed and reviewed by the maintainer. This page summarizes how. The agent definitions and working notes are internal and are not part of this repository.

## What the maintainer decides

Product scope, every architecture decision, contract changes, what ships and what gets committed. Agents propose; open questions are put to the maintainer instead of being assumed. Nothing is pushed, merged or deployed by an agent.

## Agents

Each agent has a narrow role, its own tool permissions and a fixed area of the code it may edit.

| Agent | Role | Edits |
|---|---|---|
| architect | Designs architecture, domain boundaries and API contract proposals before implementation; reviews critical changes | nothing (read-only) |
| backend | C# domain, application and API logic, API and integration tests | `apps/api` (except persistence) |
| database | SQL Server schema, EF Core mappings, constraints, migrations | `apps/api/.../Infrastructure` |
| web | Angular screens, forms, typed API integration, web tests | `apps/web` |
| mobile | Ionic + Capacitor screens and iOS integration, mobile tests | `apps/mobile` |
| qa | Independent review of a finished change against requirements, contracts, tests and stock correctness | nothing (read-only) |
| ui-ux designer | Design directions, prototypes, critique of real rendered screens | design material only |

Models are chosen by task risk. Routine work runs on a mid-size model; stock-critical work (reservation, concurrency, ledger, need calculation) uses the strongest model at high effort for design and review, and is never downgraded to save cost.

## Skills

| Skill | Purpose |
|---|---|
| `plan-feature` | Turns a confirmed requirement into a contract-first plan with a test matrix. Produces a plan, not code |
| `verify-feature` | Checks a change against business rules and runs only the scoped, existing tests and builds; returns PASS / FAIL / BLOCKED with evidence |
| `ui-ux-pro-max` | Design-intelligence skill (styles, palettes, typography, accessibility guidance) used by the designer agent |

Path-scoped rules keep each agent inside its area (backend, web, mobile conventions).

Browser tooling: Claude in Chrome for inspecting real rendered screens, and Playwright for end-to-end smoke tests and the screenshots in the user guide.

## Working method

1. Read the requirement and the relevant decision records; separate confirmed decisions from proposals and open questions.
2. Contract first: the OpenAPI document is agreed before backend or client code; client types are generated from it, never hand-edited.
3. Smallest independently testable vertical slice, implemented only inside the owning agent's area.
4. Tests are written by the implementing agent; QA reviews coverage and results independently and does not write tests.
5. UI work is judged on real renders (light/dark, narrow/wide), not on passing tests.
6. A task is done only when relevant tests, builds and acceptance checks pass; unrun checks are reported as unrun.

## Caveats

AI-generated code is reviewed through tests, contract-conformance checks and QA passes, which reduce but do not remove the chance of mistakes. Review it as you would any other contribution.
