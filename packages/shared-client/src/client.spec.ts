import { describe, expect, it, vi } from 'vitest';
import { ApiClient, type StoredTokens, type TokenStore } from './client';
import { ApiError, NetworkError } from './errors';
import { parseVariantId } from './variant-id';

const user = { userId: 'u', userName: 'ayse.kaya', displayName: 'Ayşe', roles: ['Shelf'], permissions: ['Catalog.Read'] };

function json(status: number, body: unknown, contentType = 'application/json', headers: Record<string, string> = {}) {
  return new Response(body === undefined ? null : JSON.stringify(body), {
    status,
    headers: { 'Content-Type': contentType, ...headers },
  });
}

function problem(status: number, code: string) {
  return json(status, { type: `urn:yapimarket:problem:${code}`, title: code, status, detail: 'd', traceId: 't', code }, 'application/problem+json');
}

function memoryStore(initial: StoredTokens | null): TokenStore & { current: StoredTokens | null } {
  const store = {
    current: initial,
    load: async () => store.current,
    save: async (tokens: StoredTokens | null) => {
      store.current = tokens;
    },
  };
  return store;
}

const tokenResponse = (n: number) => ({
  tokenType: 'Bearer',
  accessToken: `access-${n}`,
  accessTokenExpiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
  refreshToken: `refresh-${n}`.padEnd(43, 'x'),
  refreshTokenExpiresAt: new Date(Date.now() + 7 * 86_400_000).toISOString(),
  user,
});

describe('parseVariantId', () => {
  it.each([
    ['10042', 10042],
    ['0010042', 10042],
    [' 7 ', 7],
    ['2147483647', 2147483647],
  ])('accepts %s', (input, expected) => expect(parseVariantId(input)).toBe(expected));

  it.each(['', '0', '-5', 'abc', '1.5', '1e3', '+5', '2147483648', '12 3'])('rejects %j', (input) =>
    expect(parseVariantId(input)).toBeNull(),
  );
});

describe('ApiClient (cookie channel)', () => {
  it('fetches the CSRF cookie before login and echoes the token header', async () => {
    const calls: { url: string; init: RequestInit }[] = [];
    const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      return url.endsWith('/csrf') ? json(204, undefined) : json(200, user);
    });
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'tok' });

    await expect(client.login({ userName: 'ayse.kaya', password: 'pw' })).resolves.toEqual(user);

    expect(calls.map((c) => c.url)).toEqual(['/api/v1/auth/csrf', '/api/v1/auth/login']);
    expect((calls[1]?.init.headers as Record<string, string>)['X-XSRF-TOKEN']).toBe('tok');
    expect(calls[1]?.init.credentials).toBe('same-origin');
  });

  it('retries once after 403 CSRF_TOKEN_INVALID with a fresh token', async () => {
    let attempt = 0;
    const fetchFn = vi.fn(async (url: string) => {
      if (url.endsWith('/csrf')) return json(204, undefined);
      return ++attempt === 1 ? problem(403, 'CSRF_TOKEN_INVALID') : json(204, undefined);
    });
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'tok' });

    await client.logout();

    expect(fetchFn.mock.calls.map((c) => c[0])).toEqual([
      '/api/v1/auth/logout',
      '/api/v1/auth/csrf',
      '/api/v1/auth/logout',
    ]);
  });

  it('treats 401 on logout as success', async () => {
    const client = new ApiClient({ baseUrl: '', fetch: (async () => problem(401, 'UNAUTHENTICATED')) as never });
    await expect(client.logout()).resolves.toBeUndefined();
  });

  it('maps problem+json to ApiError with code, field errors and Retry-After', async () => {
    const body = {
      type: 'urn:yapimarket:problem:validation-failed', title: 'v', status: 400, detail: 'd', traceId: 't',
      code: 'VALIDATION_FAILED', errors: { pageSize: ['too big'] },
    };
    const client = new ApiClient({
      baseUrl: '',
      fetch: (async () => json(429, body, 'application/problem+json', { 'Retry-After': '30' })) as never,
    });

    const error = await client.listVariants({ pageSize: 500 }).catch((e: unknown) => e);

    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(429);
    expect((error as ApiError).code).toBe('VALIDATION_FAILED');
    expect((error as ApiError).fieldErrors).toEqual({ pageSize: ['too big'] });
    expect((error as ApiError).retryAfterSeconds).toBe(30);
  });

  it('keeps the status for non-JSON error bodies and wraps transport failures', async () => {
    const html = new ApiClient({ baseUrl: '', fetch: (async () => new Response('<html>', { status: 502 })) as never });
    await expect(html.getCurrentUser()).rejects.toMatchObject({ status: 502, problem: undefined });

    const offline = new ApiClient({ baseUrl: '', fetch: (async () => { throw new TypeError('x'); }) as never });
    await expect(offline.getCurrentUser()).rejects.toBeInstanceOf(NetworkError);
  });

  it('builds catalog queries without undefined values and encodes booleans', async () => {
    const fetchFn = vi.fn(async (_url: string) => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    const client = new ApiClient({ baseUrl: 'https://host:5001', fetch: fetchFn as never });

    await client.listVariants({ page: 2, pageSize: 20, isActive: false, sort: '-salesPrice', brandId: undefined });

    expect(fetchFn.mock.calls[0]?.[0]).toBe('https://host:5001/api/v1/variants?page=2&pageSize=20&isActive=false&sort=-salesPrice');
  });

  it('rejects an invalid variantId before sending', () => {
    const fetchFn = vi.fn();
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never });
    expect(() => client.getVariant(0)).toThrow(RangeError);
    expect(fetchFn).not.toHaveBeenCalled();
  });
});

describe('ApiClient (bearer channel)', () => {
  it('stores both tokens on sign-in and sends the bearer header', async () => {
    const store = memoryStore(null);
    const fetchFn = vi.fn(async (url: string, _init?: RequestInit) =>
      url.endsWith('/token') ? json(200, tokenResponse(1)) : json(200, user),
    );
    const client = new ApiClient({ baseUrl: 'https://h', fetch: fetchFn as never, tokenStore: store, credentials: 'omit' });

    await client.signIn({ userName: 'ayse.kaya', password: 'pw' });
    await client.getCurrentUser();

    expect(store.current?.accessToken).toBe('access-1');
    const init = fetchFn.mock.calls[1]?.[1];
    expect((init?.headers as Record<string, string>)['Authorization']).toBe('Bearer access-1');
    expect(init?.credentials).toBe('omit');
  });

  it('refreshes single-flight and persists the rotated token once for concurrent expired calls', async () => {
    const expired: StoredTokens = {
      accessToken: 'old', accessTokenExpiresAt: new Date(Date.now() - 1000).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    };
    const store = memoryStore(expired);
    const fetchFn = vi.fn(async (url: string) => {
      if (url.endsWith('/refresh')) return json(200, tokenResponse(2));
      return json(200, user);
    });
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, tokenStore: store });

    await Promise.all([client.getCurrentUser(), client.getCurrentUser()]);

    const refreshCalls = fetchFn.mock.calls.filter((c) => String(c[0]).endsWith('/refresh'));
    expect(refreshCalls).toHaveLength(1);
    expect(store.current?.accessToken).toBe('access-2');
  });

  it('does not resend an already rotated refresh token after a stale 401 (ADR-052)', async () => {
    const store = memoryStore({
      accessToken: 'stale', accessTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    });
    const rotated: StoredTokens = {
      accessToken: 'fresh', accessTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
      refreshToken: 'n'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    };
    const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
      if (url.endsWith('/refresh')) return json(200, tokenResponse(9));
      if ((init.headers as Record<string, string>)['Authorization'] === 'Bearer stale') {
        store.current = rotated; // another call rotated the session meanwhile
        return problem(401, 'UNAUTHENTICATED');
      }
      return json(200, user);
    });
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, tokenStore: store });

    await client.getCurrentUser();

    expect(fetchFn.mock.calls.filter((c) => String(c[0]).endsWith('/refresh'))).toHaveLength(0);
  });

  it('sign-out waits for a running refresh so no token returns after logout (ADR-052)', async () => {
    const store = memoryStore({
      accessToken: 'a', accessTokenExpiresAt: new Date(Date.now() - 1000).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    });
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => { release = resolve; });
    const fetchFn = vi.fn(async (url: string) => {
      if (url.endsWith('/refresh')) {
        await gate;
        return json(200, tokenResponse(2));
      }
      return url.endsWith('/revoke') ? json(204, undefined) : json(200, user);
    });
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, tokenStore: store });

    const call = client.getCurrentUser();
    await vi.waitFor(() => expect(fetchFn).toHaveBeenCalled());
    const out = client.signOut();
    release();
    await Promise.all([call, out]);

    expect(store.current).toBeNull();
    const revoke = fetchFn.mock.calls.find((c) => String(c[0]).endsWith('/revoke'));
    expect(String((revoke?.[1] as RequestInit).body)).toContain('refresh-2');
  });

  it('never refreshes once the store is empty or sign-out is running (ADR-052)', async () => {
    const live: StoredTokens = {
      accessToken: 'a', accessTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    };
    // 1) signed out meanwhile: store is empty when the 401 triggers a refresh
    const emptied = memoryStore(live);
    const fetchA = vi.fn(async (url: string) => {
      if (url.endsWith('/refresh')) return json(200, tokenResponse(2));
      emptied.current = null;
      return problem(401, 'UNAUTHENTICATED');
    });
    const clientA = new ApiClient({ baseUrl: '', fetch: fetchA as never, tokenStore: emptied });
    await expect(clientA.getCurrentUser()).rejects.toMatchObject({ status: 401 });
    expect(fetchA.mock.calls.filter((c) => String(c[0]).endsWith('/refresh'))).toHaveLength(0);

    // 2) a refresh requested while the revoke call is running is refused
    const store = memoryStore(live);
    let releaseRevoke: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => { releaseRevoke = resolve; });
    const fetchB = vi.fn(async (url: string) => {
      if (url.endsWith('/revoke')) { await gate; return json(204, undefined); }
      if (url.endsWith('/refresh')) return json(200, tokenResponse(3));
      return problem(401, 'UNAUTHENTICATED');
    });
    const clientB = new ApiClient({ baseUrl: '', fetch: fetchB as never, tokenStore: store });
    const out = clientB.signOut();
    await vi.waitFor(() => expect(fetchB).toHaveBeenCalled());
    await expect(clientB.getCurrentUser()).rejects.toMatchObject({ status: 401 });
    releaseRevoke();
    await out;
    expect(store.current).toBeNull();
    expect(fetchB.mock.calls.filter((c) => String(c[0]).endsWith('/refresh'))).toHaveLength(0);
  });

  it('clears the session and notifies when the refresh token is rejected', async () => {
    const onSessionExpired = vi.fn();
    const store = memoryStore({
      accessToken: 'a', accessTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    });
    const fetchFn = vi.fn(async (url: string) =>
      url.endsWith('/refresh') ? problem(401, 'REFRESH_TOKEN_INVALID') : problem(401, 'UNAUTHENTICATED'),
    );
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, tokenStore: store, onSessionExpired });

    await expect(client.getCurrentUser()).rejects.toMatchObject({ status: 401, code: 'REFRESH_TOKEN_INVALID' });

    expect(store.current).toBeNull();
    expect(onSessionExpired).toHaveBeenCalledOnce();
  });

  it('keeps the tokens when the refresh fails because of the network', async () => {
    const store = memoryStore({
      accessToken: 'a', accessTokenExpiresAt: new Date(Date.now() - 1000).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    });
    const client = new ApiClient({ baseUrl: '', fetch: (async () => { throw new TypeError('offline'); }) as never, tokenStore: store });

    await expect(client.getCurrentUser()).rejects.toBeInstanceOf(NetworkError);
    expect(store.current).not.toBeNull();
  });

  it('clears local tokens on sign-out even if revoke fails', async () => {
    const store = memoryStore({
      accessToken: 'a', accessTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
      refreshToken: 'r'.repeat(43), refreshTokenExpiresAt: new Date(Date.now() + 1e6).toISOString(),
    });
    const client = new ApiClient({ baseUrl: '', fetch: (async () => { throw new TypeError('offline'); }) as never, tokenStore: store });

    await expect(client.signOut()).rejects.toBeInstanceOf(NetworkError);
    expect(store.current).toBeNull();
  });

  it('reports 401 without calling the API when no tokens are stored', async () => {
    const fetchFn = vi.fn();
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, tokenStore: memoryStore(null) });
    await expect(client.getCurrentUser()).rejects.toMatchObject({ status: 401 });
    expect(fetchFn).not.toHaveBeenCalled();
  });
});
