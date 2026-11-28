import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';
import { ApiError, InvalidResponseError, NetworkError } from './errors';

const SECRET_PASSWORD = 'S3cret-pw-do-not-leak';

function problemResponse(status: number, code: string, extra: Record<string, unknown> = {}) {
  return new Response(
    JSON.stringify({ type: `urn:yapimarket:problem:${code}`, title: code, status, detail: 'd', traceId: 't', code, ...extra }),
    { status, headers: { 'Content-Type': 'application/problem+json' } },
  );
}

const variant = {
  variantId: 10005,
  sku: 'CMT-GRI-25KG',
  salesPrice: '245.50',
  isActive: true,
  unit: { unitId: 1, code: 'BAG', name: 'Torba' },
  productFamily: { productFamilyId: 1, name: 'Çimento', brand: null, category: { categoryId: 1, name: 'Yapı' } },
};

afterEach(() => {
  vi.useRealTimers();
});

describe('ApiClient error semantics', () => {
  it('separates 401 (session) from 403 (permission) and does not retry a plain 403', async () => {
    const fetchFn = vi
      .fn()
      .mockResolvedValueOnce(problemResponse(401, 'UNAUTHENTICATED'))
      .mockResolvedValueOnce(problemResponse(403, 'FORBIDDEN'));
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn });

    const unauthenticated = await client.getVariant(1).catch((e: unknown) => e);
    const forbidden = await client.getVariant(1).catch((e: unknown) => e);

    expect(unauthenticated).toBeInstanceOf(ApiError);
    expect((unauthenticated as ApiError).isUnauthenticated).toBe(true);
    expect((unauthenticated as ApiError).isForbidden).toBe(false);
    expect((forbidden as ApiError).isForbidden).toBe(true);
    expect((forbidden as ApiError).isUnauthenticated).toBe(false);
    expect(fetchFn).toHaveBeenCalledTimes(2); // no automatic retry for 401/403 on a read
  });

  it('retries the CSRF failure only once and then surfaces the error', async () => {
    const fetchFn = vi.fn(async (url: string) =>
      url.endsWith('/csrf') ? new Response(null, { status: 204 }) : problemResponse(403, 'CSRF_TOKEN_INVALID'),
    );
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'tok' });

    const error = await client.login({ userName: 'a', password: 'b' }).catch((e: unknown) => e);

    expect((error as ApiError).code).toBe('CSRF_TOKEN_INVALID');
    // csrf, login, csrf, login: exactly one retry
    expect(fetchFn.mock.calls.map((c) => String(c[0]))).toEqual([
      '/api/v1/auth/csrf',
      '/api/v1/auth/login',
      '/api/v1/auth/csrf',
      '/api/v1/auth/login',
    ]);
  });

  it('falls back to the HTTP status for unknown error codes', async () => {
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn().mockResolvedValue(problemResponse(409, 'SOMETHING_NEW')) });
    const error = (await client.getVariant(1).catch((e: unknown) => e)) as ApiError;
    expect(error.status).toBe(409);
    expect(error.code).toBe('SOMETHING_NEW');
  });
});

describe('ApiClient transport and parsing', () => {
  it('wraps fetch rejections in NetworkError without leaking URL, headers or cause text in the message', async () => {
    const fetchFn = vi.fn().mockRejectedValue(new TypeError(`Failed to fetch https://internal.example/api?token=abc`));
    const client = new ApiClient({ baseUrl: 'https://internal.example', fetch: fetchFn });

    const error = (await client.getVariant(1).catch((e: unknown) => e)) as NetworkError;

    expect(error).toBeInstanceOf(NetworkError);
    expect(error.timedOut).toBe(false);
    expect(error.message).toBe('Network request failed');
    expect(error.message).not.toContain('internal.example');
    expect(error.message).not.toContain('token');
  });

  it('aborts after the timeout and reports timedOut', async () => {
    vi.useFakeTimers();
    const fetchFn = vi.fn(
      (_url: string, init: RequestInit) =>
        new Promise<Response>((_resolve, reject) => {
          init.signal?.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError')));
        }),
    );
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, timeoutMs: 5_000 });

    const pending = client.getVariant(1).catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(5_001);
    const error = (await pending) as NetworkError;

    expect(error).toBeInstanceOf(NetworkError);
    expect(error.timedOut).toBe(true);
    expect(error.message).toBe('Network request timed out');
  });

  it('clears its timer after success, after an error response and after a 204', async () => {
    vi.useFakeTimers();
    const responses = [
      new Response(JSON.stringify(variant), { status: 200 }),
      problemResponse(404, 'VARIANT_NOT_FOUND'),
      new Response(null, { status: 204 }),
    ];
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn(async () => responses.shift()!) as never, timeoutMs: 5_000 });

    await client.getVariant(10005);
    expect(vi.getTimerCount()).toBe(0);
    await client.getVariant(10005).catch(() => undefined);
    expect(vi.getTimerCount()).toBe(0);
    await client.getCsrfToken(); // 204 path
    expect(vi.getTimerCount()).toBe(0);
  });

  it('timeoutMs: 0 disables the timeout (no timer, no abort)', async () => {
    vi.useFakeTimers();
    let signal: AbortSignal | undefined;
    const fetchFn = vi.fn(async (_url: string, init: RequestInit) => {
      signal = init.signal ?? undefined;
      expect(vi.getTimerCount()).toBe(0); // nothing scheduled while the request runs
      return new Response(JSON.stringify(variant), { status: 200 });
    });
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, timeoutMs: 0 });

    const pending = client.getVariant(10005);
    await vi.advanceTimersByTimeAsync(10 * 60_000);
    await expect(pending).resolves.toMatchObject({ variantId: 10005 });
    expect(signal?.aborted).toBe(false);
  });

  it('reports a timeout that fires while the response body is still being read', async () => {
    vi.useFakeTimers();
    const hangingBody = {
      ok: true,
      status: 200,
      headers: new Headers(),
      json: () => new Promise((_resolve, reject) => setTimeout(() => reject(new SyntaxError('aborted body')), 6_000)),
    };
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn().mockResolvedValue(hangingBody) as never, timeoutMs: 5_000 });

    const pending = client.getVariant(1).catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(6_001);
    const error = (await pending) as NetworkError;

    expect(error).toBeInstanceOf(NetworkError);
    expect(error.timedOut).toBe(true);
  });

  it('turns a 2xx response with a non-JSON body into InvalidResponseError without echoing the body', async () => {
    const body = '<html>proxy page with secret-ish text</html>';
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn().mockResolvedValue(new Response(body, { status: 200 })) });

    const error = (await client.getVariant(1).catch((e: unknown) => e)) as InvalidResponseError;

    expect(error).toBeInstanceOf(InvalidResponseError);
    expect(error.status).toBe(200);
    expect(error.message).not.toContain('proxy page');
  });

  it('keeps money as the exact decimal string and tolerates unknown members and null brand', async () => {
    const withExtras = { ...variant, futureField: { a: 1 } };
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn().mockResolvedValue(new Response(JSON.stringify(withExtras), { status: 200 })) });

    const result = await client.getVariant(10005);

    expect(result.salesPrice).toBe('245.50');
    expect(typeof result.salesPrice).toBe('string');
    expect(result.productFamily.brand).toBeNull();
  });

  it('keeps a trailing-zero price string untouched through a list page', async () => {
    const page = { items: [{ ...variant, salesPrice: '1200.00' }], totalCount: 1, page: 1, pageSize: 20 };
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn().mockResolvedValue(new Response(JSON.stringify(page), { status: 200 })) });

    const result = await client.listVariants({ page: 1, pageSize: 20, isActive: false });

    expect(result.items[0]?.salesPrice).toBe('1200.00');
  });
});

describe('ApiClient sensitive data', () => {
  it('never puts the password, tokens or the response detail into error messages or stacks', async () => {
    const fetchFn = vi.fn(async (url: string) =>
      url.endsWith('/csrf')
        ? new Response(null, { status: 204 })
        : problemResponse(401, 'INVALID_CREDENTIALS', { detail: `user ayse password ${SECRET_PASSWORD}`, traceId: 'trace-1' }),
    );
    const client = new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-secret' });

    const error = (await client.login({ userName: 'ayse', password: SECRET_PASSWORD }).catch((e: unknown) => e)) as ApiError;

    expect(error.message).toBe('INVALID_CREDENTIALS'); // problem.title only
    expect(`${error.message}\n${error.stack ?? ''}`).not.toContain(SECRET_PASSWORD);
    expect(`${error.message}\n${error.stack ?? ''}`).not.toContain('csrf-secret');
  });

  it('does not log anything to the console on failures', async () => {
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((m) => vi.spyOn(console, m).mockImplementation(() => undefined));
    const client = new ApiClient({ baseUrl: '', fetch: vi.fn().mockRejectedValue(new TypeError('offline')) });
    await client.getVariant(1).catch(() => undefined);
    for (const spy of spies) {
      expect(spy).not.toHaveBeenCalled();
      spy.mockRestore();
    }
  });
});
