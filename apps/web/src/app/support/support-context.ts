import { ApiError } from '@yapi/shared-client';

/**
 * Last server error trace id seen in this session (attached to support requests). No app-version source exists
 * in the web app yet, so `appVersion` is not sent (optional in the contract).
 */
let last: string | undefined;

/** The 32-hex trace-id part of a W3C traceparent, else the raw value when it fits the contract pattern. */
export function traceIdPart(raw: string | undefined): string | undefined {
  if (!raw) return undefined;
  const hex = /[0-9a-f]{32}/i.exec(raw)?.[0];
  if (hex) return hex;
  return /^[A-Za-z0-9._:-]{1,64}$/.test(raw) ? raw : undefined;
}
export function recordTrace(error: unknown): void {
  if (error instanceof ApiError && error.status >= 400) last = traceIdPart(error.problem?.traceId) ?? last;
}
export const lastTraceId = (): string | undefined => last;
export const clearTrace = (): void => { last = undefined; };
