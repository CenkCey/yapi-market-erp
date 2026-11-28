import { TestBed } from '@angular/core/testing';
import { ApiError, COOKIE_READER, PLATFORM_FETCH, PlatformApi } from './api';
import { empty, fakeFetch, json, problem, sampleDetail } from './helpers';

function setup(handler: Parameters<typeof fakeFetch>[0], cookie: () => string | null = () => 'tok-1') {
  const f = fakeFetch(handler);
  TestBed.configureTestingModule({
    providers: [{ provide: PLATFORM_FETCH, useValue: f.fetch }, { provide: COOKIE_READER, useValue: cookie }],
  });
  return { api: TestBed.inject(PlatformApi), calls: f.calls };
}

describe('PlatformApi', () => {
  it('sends the CSRF cookie in X-XSRF-PLATFORM on unsafe requests only', async () => {
    const { api, calls } = setup(() => json(200, { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: true }));
    await api.me();
    await api.login('a', 'pw');
    expect(calls[0].headers['X-XSRF-PLATFORM']).toBeUndefined();
    expect(calls[1].headers['X-XSRF-PLATFORM']).toBe('tok-1');
    expect(calls[1].url).toBe('/api/platform/v1/auth/login');
    expect(calls[1].body).toEqual({ userName: 'a', password: 'pw' });
  });

  it('fetches the CSRF token first when the cookie is missing, and re-reads it after login', async () => {
    let cookie: string | null = null;
    const { api, calls } = setup((c) => {
      if (c.url.endsWith('/auth/csrf')) { cookie = 'fresh'; return empty(); }
      if (c.url.endsWith('/auth/login')) { cookie = 'rotated'; return json(200, { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: true }); }
      return empty();
    }, () => cookie);
    await api.login('a', 'pw');
    expect(calls.map((c) => c.url.split('/').pop())).toEqual(['csrf', 'login']);
    expect(calls[1].headers['X-XSRF-PLATFORM']).toBe('fresh');
    await api.logout();
    expect(calls[2].headers['X-XSRF-PLATFORM']).toBe('rotated');
  });

  it('retries a write exactly once after 403 CSRF_TOKEN_INVALID with a refreshed token', async () => {
    let cookie = 'old';
    let posts = 0;
    const { api, calls } = setup((c) => {
      if (c.url.endsWith('/csrf')) { cookie = 'new'; return empty(); }
      posts++;
      return posts === 1 ? problem(403, 'CSRF_TOKEN_INVALID') : json(201, sampleDetail(), { ETag: '"v2"' });
    }, () => cookie);
    const r = await api.addMessage('id', 'hi');
    expect(r.etag).toBe('"v2"');
    expect(calls.filter((c) => c.method === 'POST').map((c) => c.headers['X-XSRF-PLATFORM'])).toEqual(['old', 'new']);
  });

  it('gives up after one CSRF retry', async () => {
    const { api, calls } = setup((c) => (c.url.endsWith('/csrf') ? empty() : problem(403, 'CSRF_TOKEN_INVALID')));
    await expect(api.addMessage('id', 'hi')).rejects.toMatchObject({ status: 403, code: 'CSRF_TOKEN_INVALID' });
    expect(calls.filter((c) => c.method === 'POST')).toHaveLength(2);
  });

  it('sends If-Match exactly as given for status and priority', async () => {
    const { api, calls } = setup(() => json(200, sampleDetail(), { ETag: '"v3"' }));
    await api.changeStatus('id', 'RESOLVED', '"abc"');
    await api.changePriority('id', 'HIGH', '"abc"');
    expect(calls[0].headers['If-Match']).toBe('"abc"');
    expect(calls[1].headers['If-Match']).toBe('"abc"');
    expect(calls[0].body).toEqual({ status: 'RESOLVED' });
  });

  it('calls the unauthorized hook on 401 (not for login) and maps the problem', async () => {
    const { api } = setup(() => problem(401, 'UNAUTHENTICATED'));
    const hook = vi.fn();
    api.hooks = { onUnauthorized: hook };
    await expect(api.me()).rejects.toMatchObject({ status: 401, traceId: 'trace-1' });
    expect(hook).toHaveBeenCalledTimes(1);
    await expect(api.login('a', 'b')).rejects.toBeInstanceOf(ApiError);
    expect(hook).toHaveBeenCalledTimes(1);
  });

  it('maps 409 and 428 and never keeps the server detail text', async () => {
    const { api } = setup((c) => (c.url.endsWith('/status') ? problem(409, 'STALE_VERSION') : problem(428, 'PRECONDITION_REQUIRED')));
    const e409 = await api.changeStatus('id', 'RESOLVED', '"x"').catch((e) => e);
    expect(e409).toMatchObject({ status: 409, code: 'STALE_VERSION' });
    expect(JSON.stringify(e409)).not.toContain('SECRET');
    expect(e409.message).not.toContain('SECRET');
    await expect(api.changePriority('id', 'LOW', '"x"')).rejects.toMatchObject({ status: 428, code: 'PRECONDITION_REQUIRED' });
  });

  it('parses Retry-After seconds on 429 and reports password reasons', async () => {
    const { api } = setup((c) => (c.url.endsWith('/login') ? problem(429, 'RATE_LIMITED', {}, { 'Retry-After': '42' }) : problem(400, 'PASSWORD_REJECTED', { reasons: ['TooShort', 'TooCommon'] })));
    await expect(api.login('a', 'b')).rejects.toMatchObject({ status: 429, retryAfter: 42 });
    await expect(api.changeOwnPassword('a', 'b')).rejects.toMatchObject({ reasons: ['TooShort', 'TooCommon'] });
  });

  it('turns a network failure into ApiError status 0', async () => {
    const { api } = setup(() => { throw new TypeError('offline'); });
    await expect(api.me()).rejects.toMatchObject({ status: 0, code: 'NETWORK' });
  });

  it('returns the 202 challenge from login without treating it as a user', async () => {
    const { api } = setup(() => json(202, { mfaRequired: true, expiresInSeconds: 300 }));
    expect(await api.login('a', 'pw')).toEqual({ mfaRequired: true, expiresInSeconds: 300 });
  });

  it('verifyMfa sends one member with the CSRF header; the rotated cookie is used after', async () => {
    let cookie = 'old';
    const u = { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: true };
    const { api, calls } = setup((c) => {
      if (c.url.endsWith('/mfa/verify')) { cookie = 'rotated'; return json(200, u); }
      return empty();
    }, () => cookie);
    await api.verifyMfa({ code: '123456' });
    await api.logout();
    expect(calls[0].url).toBe('/api/platform/v1/auth/mfa/verify');
    expect(calls[0].body).toEqual({ code: '123456' });
    expect(calls[0].headers['X-XSRF-PLATFORM']).toBe('old');
    expect(calls[1].headers['X-XSRF-PLATFORM']).toBe('rotated');
  });

  it('maps enrolment calls and fires the enrolment hook on 403 MFA_ENROLLMENT_REQUIRED', async () => {
    const { api, calls } = setup((c) =>
      c.url.endsWith('/enrollment') ? json(200, { otpauthUri: 'otpauth://x', manualKey: 'ABCD', algorithm: 'SHA1', digits: 6, period: 30 })
      : c.url.endsWith('/confirm') ? json(200, { recoveryCodes: ['A', 'B'] })
      : problem(403, 'MFA_ENROLLMENT_REQUIRED'));
    expect((await api.startMfaEnrollment('pw')).manualKey).toBe('ABCD');
    expect(await api.confirmMfaEnrollment('123456')).toEqual(['A', 'B']);
    expect(calls[0].body).toEqual({ currentPassword: 'pw' });
    const hook = vi.fn();
    api.hooks = { onMfaEnrollmentRequired: hook };
    await expect(api.me()).rejects.toMatchObject({ status: 403, code: 'MFA_ENROLLMENT_REQUIRED' });
    expect(hook).toHaveBeenCalledTimes(1);
  });

  it('builds the list query without empty parameters', async () => {
    const { api, calls } = setup(() => json(200, { items: [], nextCursor: null }));
    await api.list(null, null);
    await api.list('OPEN', 'cur');
    expect(calls[0].url).toBe('/api/platform/v1/support-requests?pageSize=25');
    expect(calls[1].url).toBe('/api/platform/v1/support-requests?status=OPEN&cursor=cur&pageSize=25');
  });
});
