import { describe, expect, it, vi } from 'vitest';
import { ApiClient, newIdempotencyKey, type StoredTokens, type TokenStore } from './client';
import { ApiError, InvalidResponseError } from './errors';

const userSummary = { userId: 'u', displayName: 'Ayşe Kaya' };

const draft = {
  openingBalanceId: 501,
  status: 'DRAFT',
  lines: [],
  createdAt: '2026-11-07T10:00:00Z',
  createdBy: userSummary,
  postedAt: null,
  postedBy: null,
  cancelledAt: null,
  cancelledBy: null,
};

function json(status: number, body: unknown, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function problem(status: number, code: string, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify({ type: `urn:yapimarket:problem:${code}`, title: code, status, detail: 'd', traceId: 't', code }), {
    status,
    headers: { 'Content-Type': 'application/problem+json', ...headers },
  });
}

function recorder(respond: (url: string, init: RequestInit) => Response) {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return respond(url, init);
  });
  return { calls, fetchFn };
}

const cookieClient = (fetchFn: unknown) => new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' });

describe('ApiClient stock reads', () => {
  it('sends filters as query string and omits undefined members', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await cookieClient(fetchFn).getStockBalances({ page: 2, pageSize: 20, sort: '-totalOnHand', isActive: false, categoryId: undefined });
    expect(calls[0]!.url).toBe('/api/v1/stock/balances?page=2&pageSize=20&sort=-totalOnHand&isActive=false');
    expect(calls[0]!.init.method).toBe('GET');
  });

  it('keeps the movement cursor opaque and unchanged', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { items: [], nextCursor: null }));
    await cookieClient(fetchFn).getStockMovements({ cursor: 'AbC-_9=', variantId: 7, location: 'WAREHOUSE', movementType: 'OPENING', pageSize: 50 });
    expect(calls[0]!.url).toBe('/api/v1/stock/movements?cursor=AbC-_9%3D&variantId=7&location=WAREHOUSE&movementType=OPENING&pageSize=50');
  });

  it('lists audit events with repeated eventType and an opaque cursor', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { items: [], nextCursor: null }));
    await cookieClient(fetchFn).listAuditEvents({ cursor: 'AbC-_9=', eventType: ['UserCreated', 'UserRolesChanged'], entityType: 'User', entityId: 'u1', pageSize: 50 });
    expect(calls[0]!.url).toBe('/api/v1/audit-events?cursor=AbC-_9%3D&eventType=UserCreated&eventType=UserRolesChanged&entityType=User&entityId=u1&pageSize=50');
    expect(calls[0]!.init.method).toBe('GET');
  });

  it('lists opening balances with status and sort', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await cookieClient(fetchFn).listOpeningBalances({ status: 'DRAFT', sort: 'openingBalanceId' });
    expect(calls[0]!.url).toBe('/api/v1/opening-balances?status=DRAFT&sort=openingBalanceId');
  });

  it('returns the document with its ETag, unchanged', async () => {
    const { fetchFn } = recorder(() => json(200, draft, { ETag: '"AAAAAAAAB9E="' }));
    const result = await cookieClient(fetchFn).getOpeningBalance(501);
    expect(result.etag).toBe('"AAAAAAAAB9E="');
    expect(result.value.openingBalanceId).toBe(501);
  });

  it('refuses a document response without an ETag', async () => {
    const { fetchFn } = recorder(() => json(200, draft));
    await expect(cookieClient(fetchFn).getOpeningBalance(501)).rejects.toBeInstanceOf(InvalidResponseError);
  });

  it.each([0, -1, 1.5, Number.NaN, Number.MAX_SAFE_INTEGER + 1])('rejects the document id %s before any request', (id) => {
    const { fetchFn } = recorder(() => json(200, draft));
    expect(() => cookieClient(fetchFn).getOpeningBalance(id)).toThrow(RangeError);
    expect(fetchFn).not.toHaveBeenCalled();
  });
});

describe('ApiClient opening-balance writes', () => {
  const lines = [{ variantId: 7, location: 'WAREHOUSE' as const, quantity: '12.000' }];

  it('create sends the antiforgery header and returns ETag and Location, without an idempotency key', async () => {
    const { calls, fetchFn } = recorder(() => json(201, draft, { ETag: '"v1"', Location: '/api/v1/opening-balances/501' }));
    const created = await cookieClient(fetchFn).createOpeningBalance(lines);
    expect(created).toMatchObject({ etag: '"v1"', location: '/api/v1/opening-balances/501' });
    expect(calls[0]!.init.method).toBe('POST');
    expect(calls[0]!.url).toBe('/api/v1/opening-balances');
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(calls[0]!.headers['Idempotency-Key']).toBeUndefined();
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ lines });
  });

  it('replace sends If-Match unchanged and the full line list', async () => {
    const { calls, fetchFn } = recorder(() => json(200, draft, { ETag: '"v2"' }));
    const replaced = await cookieClient(fetchFn).replaceOpeningBalanceLines(501, lines, '"v1"');
    expect(replaced.etag).toBe('"v2"');
    expect(calls[0]!.init.method).toBe('PUT');
    expect(calls[0]!.url).toBe('/api/v1/opening-balances/501/lines');
    expect(calls[0]!.headers['If-Match']).toBe('"v1"');
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
  });

  it('post sends If-Match and Idempotency-Key and no body', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { ...draft, status: 'POSTED' }, { ETag: '"v3"' }));
    const posted = await cookieClient(fetchFn).postOpeningBalance(501, '"v2"', 'key-1');
    expect(posted.value.status).toBe('POSTED');
    expect(calls[0]!.url).toBe('/api/v1/opening-balances/501/post');
    expect(calls[0]!.headers).toMatchObject({ 'If-Match': '"v2"', 'Idempotency-Key': 'key-1', 'X-XSRF-TOKEN': 'csrf-tok' });
    expect(calls[0]!.init.body).toBeUndefined();
  });

  it('cancel sends If-Match', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { ...draft, status: 'CANCELLED' }, { ETag: '"v4"' }));
    await cookieClient(fetchFn).cancelOpeningBalance(501, '"v2"');
    expect(calls[0]!.url).toBe('/api/v1/opening-balances/501/cancel');
    expect(calls[0]!.headers['If-Match']).toBe('"v2"');
  });

  it.each([
    [409, 'STALE_VERSION'],
    [409, 'INVALID_STATE_TRANSITION'],
    [409, 'OPENING_BALANCE_EXISTS'],
    [409, 'IDEMPOTENCY_KEY_REUSED'],
    [428, 'PRECONDITION_REQUIRED'],
  ])('surfaces %s %s as ApiError with the code', async (status, code) => {
    const { fetchFn } = recorder(() => problem(status, code));
    const error = await cookieClient(fetchFn).postOpeningBalance(501, '"v1"', 'k').catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({ status, code });
  });

  it('exposes the structured conflicts of OPENING_BALANCE_EXISTS and nothing for other errors', async () => {
    const conflicts = [{ variantId: 3, location: 'SHELF_AREA' }, { variantId: 7, location: 'WAREHOUSE' }];
    const withConflicts = recorder(
      () =>
        new Response(
          JSON.stringify({ type: 't', title: 't', status: 409, detail: 'free text', traceId: 'x', code: 'OPENING_BALANCE_EXISTS', conflicts }),
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        ),
    );
    const error = (await cookieClient(withConflicts.fetchFn).postOpeningBalance(501, '"v1"', 'k').catch((e: unknown) => e)) as ApiError;
    expect(error.openingBalanceConflicts).toEqual(conflicts);

    const stale = recorder(() => problem(409, 'STALE_VERSION'));
    const other = (await cookieClient(stale.fetchFn).postOpeningBalance(501, '"v1"', 'k').catch((e: unknown) => e)) as ApiError;
    expect(other.openingBalanceConflicts).toEqual([]);

    const malformed = recorder(
      () =>
        new Response(
          JSON.stringify({ type: 't', title: 't', status: 409, detail: 'x', traceId: 'x', code: 'OPENING_BALANCE_EXISTS', conflicts: [null, 'a', { variantId: 'x', location: 1 }, ...conflicts] }),
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        ),
    );
    const bad = (await cookieClient(malformed.fetchFn).postOpeningBalance(501, '"v1"', 'k').catch((e: unknown) => e)) as ApiError;
    expect(bad.openingBalanceConflicts).toEqual(conflicts);
  });

  it('surfaces 503 SERVICE_BUSY with Retry-After', async () => {
    const { fetchFn } = recorder(() => problem(503, 'SERVICE_BUSY', { 'Retry-After': '1' }));
    const error = (await cookieClient(fetchFn).postOpeningBalance(501, '"v1"', 'k').catch((e: unknown) => e)) as ApiError;
    expect(error).toMatchObject({ status: 503, code: 'SERVICE_BUSY', retryAfterSeconds: 1 });
  });

  it('re-fetches the antiforgery cookie once after CSRF_TOKEN_INVALID and keeps If-Match and the key', async () => {
    let n = 0;
    const { calls, fetchFn } = recorder((url) => {
      if (url.endsWith('/auth/csrf')) return new Response(null, { status: 204 });
      return n++ === 0 ? problem(403, 'CSRF_TOKEN_INVALID') : json(200, draft, { ETag: '"v3"' });
    });
    await cookieClient(fetchFn).postOpeningBalance(501, '"v2"', 'key-2');
    const posts = calls.filter((c) => c.url.endsWith('/post'));
    expect(posts).toHaveLength(2);
    expect(posts[1]!.headers).toMatchObject({ 'If-Match': '"v2"', 'Idempotency-Key': 'key-2' });
  });

  it('on the bearer channel sends Authorization plus the operation headers and no antiforgery header', async () => {
    const tokens: StoredTokens = {
      accessToken: 'access-1',
      accessTokenExpiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
      refreshToken: 'r'.repeat(43),
      refreshTokenExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
    };
    const store: TokenStore = { load: async () => tokens, save: async () => {} };
    const { calls, fetchFn } = recorder(() => json(200, draft, { ETag: '"v3"' }));
    const client = new ApiClient({ baseUrl: 'https://api.example', fetch: fetchFn as never, credentials: 'omit', tokenStore: store });
    await client.postOpeningBalance(501, '"v2"', 'key-3');
    expect(calls[0]!.headers).toMatchObject({ Authorization: 'Bearer access-1', 'If-Match': '"v2"', 'Idempotency-Key': 'key-3' });
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBeUndefined();
  });
});

describe('newIdempotencyKey', () => {
  it('yields distinct keys of 1..128 visible ASCII characters', () => {
    const a = newIdempotencyKey();
    const b = newIdempotencyKey();
    expect(a).not.toBe(b);
    expect(a).toMatch(/^[!-~]{1,128}$/);
  });
});
