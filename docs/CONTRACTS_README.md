# API / Database Contract Rules

- Initial phase: propose an OpenAPI document under `docs/contracts/openapi.yaml`, not yet generated.
- Endpoints are defined once, in `docs/contracts/openapi.yaml`; clients never invent endpoints.
- Contract changes are approved before web/mobile client implementation.
- Use `VariantId` as the **numeric** lookup parameter for the initial mobile flow.
- Domain rule calculations belong to Application/Domain, not in web or mobile.
- Error structure, pagination, auth handling, request idempotency and timestamps must be specified before code generation.
- Generate TypeScript client/types from approved OpenAPI as a dedicated task; do not manually edit generated code.
- Database migrations are reviewed for data loss before they run against any shared DB.

## Shared client generation (ADR-034, ADR-035)
Owner: the maintainer. Nobody hand-edits `packages/shared-client/src/generated/`.

1. **Propose:** the API change is drafted in `docs/contracts/openapi.yaml`. Web and mobile request changes through the maintainer.
2. **Approve:** the maintainer reviews and approves the YAML. Breaking changes need a new version path or explicit approval.
3. **Generate:** the maintainer runs openapi-typescript against the approved YAML. Output goes to `packages/shared-client/src/generated/` (marked `linguist-generated`, never hand-edited). Exact npm script and version are pinned when the package is created in ERP-005.
4. **Thin client:** the framework-independent helper in `packages/shared-client/src/` (outside `generated/`) is hand-written and also maintainer-owned.
5. **Commit together:** YAML change, regenerated output and helper changes go in the same commit.
6. **Consume:** web and mobile import the workspace package and write their own Angular services on top of it.
7. **Checks:** regenerating from the committed YAML must produce no diff, and the backend conformance test (runtime OpenAPI vs approved YAML, ADR-034) must pass.
