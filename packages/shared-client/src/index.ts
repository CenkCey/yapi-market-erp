// Hand-written, framework-independent entry point (maintainer-owned, ADR-035).
// Types are TEMPORARY hand-written mirrors of openapi.yaml 0.5.0 (see contract-types.ts) until a generator compatible
// with TypeScript 6 is approved; then they are replaced by ./generated/ output (never hand-edited).
export * from './contract-types';
export * from './errors';
export * from './client';
export { parseVariantId } from './variant-id';
