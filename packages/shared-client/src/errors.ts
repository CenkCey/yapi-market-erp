import type { OpeningBalanceConflict, PasswordRejectionReason, ProblemDetails } from './contract-types';

/** Non-2xx response. Branch on `code` (falling back to `status` for unknown codes), never on title/detail text (ADR-030). */
export class ApiError extends Error {
  override readonly name = 'ApiError';

  constructor(
    readonly status: number,
    /** Parsed application/problem+json, when the server sent one. */
    readonly problem?: ProblemDetails,
    /** Seconds from `Retry-After` (429). */
    readonly retryAfterSeconds?: number,
  ) {
    super(problem?.title ?? `HTTP ${status}`);
  }

  get code(): string | undefined {
    return this.problem?.code;
  }

  get isUnauthenticated(): boolean {
    return this.status === 401;
  }

  get isForbidden(): boolean {
    return this.status === 403;
  }

  get isNotFound(): boolean {
    return this.status === 404;
  }

  /** Targets of a 409 OPENING_BALANCE_EXISTS (0.5.1); empty for any other error. Never parse detail instead. */
  get openingBalanceConflicts(): OpeningBalanceConflict[] {
    const conflicts = (this.problem as { conflicts?: unknown } | undefined)?.conflicts;
    if (this.code !== 'OPENING_BALANCE_EXISTS' || !Array.isArray(conflicts)) return [];
    return conflicts.filter(
      (c): c is OpeningBalanceConflict =>
        typeof c === 'object' && c !== null && Number.isInteger((c as { variantId?: unknown }).variantId) && typeof (c as { location?: unknown }).location === 'string',
    );
  }

/** Reasons of a 400 PASSWORD_REJECTED (0.5.21); empty for any other error. */  get passwordRejectionReasons(): PasswordRejectionReason[] {    const reasons = (this.problem as { reasons?: unknown } | undefined)?.reasons;    if (this.code !== 'PASSWORD_REJECTED' || !Array.isArray(reasons)) return [];    return reasons.filter((r): r is PasswordRejectionReason => typeof r === 'string');  }
  /** Field messages of a 400 VALIDATION_FAILED, keyed by parameter / body member. */
  get fieldErrors(): Record<string, string[]> {
    return this.problem?.errors ?? {};
  }
}

/** The request never produced an HTTP response (offline, DNS, TLS, abort, timeout). The message never contains URL, headers or body. */
export class NetworkError extends Error {
  override readonly name = 'NetworkError';

  constructor(
    override readonly cause?: unknown,
    /** True when the client-side timeout fired. */
    readonly timedOut = false,
  ) {
    super(timedOut ? 'Network request timed out' : 'Network request failed');
  }
}

/** A 2xx response whose body is not the JSON the contract promises. The message never contains the body. */
export class InvalidResponseError extends Error {
  override readonly name = 'InvalidResponseError';

  constructor(readonly status: number) {
    super('Response body is not valid JSON');
  }
}
