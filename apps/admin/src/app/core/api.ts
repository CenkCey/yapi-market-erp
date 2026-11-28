import { InjectionToken, Injectable, inject } from '@angular/core';
import type {
  MfaChallenge,
  MfaEnrollment,
  PlatformUser,
  SupportPriority,
  SupportRequestDetail,
  SupportRequestPage,
  SupportStatus,
  Versioned,
} from './types';

export const BASE = '/api/platform/v1';
export const CSRF_COOKIE = '__Host-XSRF-PLATFORM';
export const CSRF_HEADER = 'X-XSRF-PLATFORM';

export const PLATFORM_FETCH = new InjectionToken<typeof fetch>('PLATFORM_FETCH', {
  providedIn: 'root',
  factory: () => (input, init) => fetch(input, init),
});
export const COOKIE_READER = new InjectionToken<(name: string) => string | null>('COOKIE_READER', {
  providedIn: 'root',
  factory: () => (name) => {
    for (const part of document.cookie.split('; ')) {
      const i = part.indexOf('=');
      if (i > 0 && part.slice(0, i) === name) return decodeURIComponent(part.slice(i + 1));
    }
    return null;
  },
});

/** Mapped error: the UI renders messages by `code` and shows only `traceId`; server `detail` text is never kept. */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    readonly traceId: string | null,
    readonly retryAfter: number | null = null,
    readonly reasons: string[] = [],
    readonly fieldErrors: Record<string, string[]> = {},
  ) {
    super(`${status} ${code}`);
  }
}

/** Set by the session service; called for every 401 (except login) and 403 PASSWORD_CHANGE_REQUIRED. */
export interface ApiHooks {
  onUnauthorized?: () => void;
  onPasswordChangeRequired?: () => void;
  onMfaEnrollmentRequired?: () => void;
}

interface Opts {
  body?: unknown;
  etag?: string | null;
  query?: Record<string, string | number | null | undefined>;
}

@Injectable({ providedIn: 'root' })
export class PlatformApi {
  private readonly doFetch = inject(PLATFORM_FETCH);
  private readonly readCookie = inject(COOKIE_READER);
  hooks: ApiHooks = {};

  /** Core request. Unsafe methods echo the CSRF cookie; one automatic retry on 403 CSRF_TOKEN_INVALID. */
  async send<T>(method: 'GET' | 'POST', path: string, opts: Opts = {}, retried = false): Promise<Versioned<T>> {
    const unsafe = method !== 'GET';
    if (unsafe && !this.readCookie(CSRF_COOKIE)) await this.getCsrfToken();
    const headers: Record<string, string> = { Accept: 'application/json' };
    if (unsafe) {
      const token = this.readCookie(CSRF_COOKIE); // re-read every time: login/logout rotate the pair
      if (token) headers[CSRF_HEADER] = token;
      if (opts.body !== undefined) headers['Content-Type'] = 'application/json';
    }
    if (opts.etag) headers['If-Match'] = opts.etag;
    const q = Object.entries(opts.query ?? {}).filter(([, v]) => v !== null && v !== undefined && v !== '');
    const url = BASE + path + (q.length ? '?' + new URLSearchParams(q.map(([k, v]) => [k, String(v)])) : '');
    let res: Response;
    try {
      res = await this.doFetch(url, {
        method,
        headers,
        credentials: 'same-origin',
        cache: 'no-store',
        body: opts.body === undefined ? undefined : JSON.stringify(opts.body),
      });
    } catch {
      throw new ApiError(0, 'NETWORK', null);
    }
    if (res.ok) {
      const text = res.status === 204 ? '' : await res.text();
      return { body: (text ? JSON.parse(text) : undefined) as T, etag: res.headers.get('ETag') };
    }
    const err = await toError(res);
    if (err.code === 'CSRF_TOKEN_INVALID' && unsafe && !retried) {
      await this.getCsrfToken();
      return this.send<T>(method, path, opts, true);
    }
    if (err.status === 401 && path !== '/auth/login') this.hooks.onUnauthorized?.();
    if (err.code === 'PASSWORD_CHANGE_REQUIRED') this.hooks.onPasswordChangeRequired?.();
    if (err.code === 'MFA_ENROLLMENT_REQUIRED') this.hooks.onMfaEnrollmentRequired?.();
    throw err;
  }

  async getCsrfToken(): Promise<void> {
    await this.send<void>('GET', '/auth/csrf');
  }
  /** 200 PlatformUser, or 202 MfaChallenge (no session yet; call verifyMfa). */
  async login(userName: string, password: string): Promise<PlatformUser | MfaChallenge> {
    return (await this.send<PlatformUser | MfaChallenge>('POST', '/auth/login', { body: { userName, password } })).body;
  }
  /** Exactly one of code (6 digits) or recoveryCode. The CSRF pair rotates on success; send() re-reads it. */
  async verifyMfa(input: { code: string } | { recoveryCode: string }): Promise<PlatformUser> {
    return (await this.send<PlatformUser>('POST', '/auth/mfa/verify', { body: input })).body;
  }
  async startMfaEnrollment(currentPassword: string): Promise<MfaEnrollment> {
    return (await this.send<MfaEnrollment>('POST', '/auth/mfa/enrollment', { body: { currentPassword } })).body;
  }
  async confirmMfaEnrollment(code: string): Promise<string[]> {
    return (await this.send<{ recoveryCodes: string[] }>('POST', '/auth/mfa/enrollment/confirm', { body: { code } })).body.recoveryCodes;
  }
  async logout(): Promise<void> {
    await this.send<void>('POST', '/auth/logout');
  }
  async me(): Promise<PlatformUser> {
    return (await this.send<PlatformUser>('GET', '/auth/me')).body;
  }
  async changeOwnPassword(currentPassword: string, newPassword: string): Promise<void> {
    await this.send<void>('POST', '/auth/password', { body: { currentPassword, newPassword } });
  }
  async list(status: SupportStatus | null, cursor: string | null, pageSize = 25): Promise<SupportRequestPage> {
    return (await this.send<SupportRequestPage>('GET', '/support-requests', { query: { status, cursor, pageSize } })).body;
  }
  get(id: string): Promise<Versioned<SupportRequestDetail>> {
    return this.send('GET', `/support-requests/${encodeURIComponent(id)}`);
  }
  addMessage(id: string, body: string): Promise<Versioned<SupportRequestDetail>> {
    return this.send('POST', `/support-requests/${encodeURIComponent(id)}/messages`, { body: { body } });
  }
  changeStatus(id: string, status: SupportStatus, etag: string): Promise<Versioned<SupportRequestDetail>> {
    return this.send('POST', `/support-requests/${encodeURIComponent(id)}/status`, { body: { status }, etag });
  }
  changePriority(id: string, priority: SupportPriority, etag: string): Promise<Versioned<SupportRequestDetail>> {
    return this.send('POST', `/support-requests/${encodeURIComponent(id)}/priority`, { body: { priority }, etag });
  }
}

async function toError(res: Response): Promise<ApiError> {
  let p: Record<string, unknown> = {};
  try {
    p = await res.json();
  } catch {
    // non-JSON body: defaults below
  }
  const ra = Number.parseInt(res.headers.get('Retry-After') ?? '', 10);
  const str = (v: unknown) => (typeof v === 'string' ? v : null);
  return new ApiError(
    res.status,
    str(p['code']) ?? `HTTP_${res.status}`,
    str(p['traceId']),
    Number.isFinite(ra) ? ra : null,
    Array.isArray(p['reasons']) ? (p['reasons'] as unknown[]).filter((r): r is string => typeof r === 'string') : [],
    p['errors'] && typeof p['errors'] === 'object' ? (p['errors'] as Record<string, string[]>) : {},
  );
}
