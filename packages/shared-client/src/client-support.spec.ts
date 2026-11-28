import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

function recorder() {
  const calls: { url: string; init: RequestInit }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init });
    return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"3"', Location: '/api/v1/support-requests/abc' } });
  });
  return { calls, fetchFn };
}

const client = (fetchFn: unknown) => new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' });
const header = (init: RequestInit, name: string) => new Headers(init.headers).get(name);

describe('support client (contract 0.5.23)', () => {
  it('maps list, get and actions to their paths and query', async () => {
    const r = recorder();
    const c = client(r.fetchFn);
    await c.listSupportRequests({ page: 2, pageSize: 20, status: 'OPEN', scope: 'all' });
    await c.getSupportRequest('3f2b8c64-5d3a-4c1e-9a52-7b1d2e9f0a11');
    await c.listSupportActions({ cursor: 'abc', pageSize: 50 });
    expect(r.calls.map((x) => x.url)).toEqual([
      '/api/v1/support-requests?page=2&pageSize=20&status=OPEN&scope=all',
      '/api/v1/support-requests/3f2b8c64-5d3a-4c1e-9a52-7b1d2e9f0a11',
      '/api/v1/support-actions?cursor=abc&pageSize=50',
    ]);
    expect(r.calls.every((x) => (x.init.method ?? 'GET') === 'GET')).toBe(true);
  });

  it('creates with the CSRF header and no Idempotency-Key, and returns the ETag and Location', async () => {
    const r = recorder();
    const created = await client(r.fetchFn).createSupportRequest({ category: 'ERROR', title: 't', body: 'b', clientChannel: 'web' });
    expect(r.calls[0]!.url).toBe('/api/v1/support-requests');
    expect(r.calls[0]!.init.method).toBe('POST');
    expect(header(r.calls[0]!.init, 'X-XSRF-TOKEN')).toBe('csrf-tok');
    expect(header(r.calls[0]!.init, 'Idempotency-Key')).toBeNull();
    expect(created.etag).toBe('"3"');
    expect(created.location).toBe('/api/v1/support-requests/abc');
  });

  it('replies without If-Match and closes with the given ETag', async () => {
    const r = recorder();
    const c = client(r.fetchFn);
    const replied = await c.addSupportMessage('id1', { body: 'hello' });
    await c.closeSupportRequest('id1', replied.etag);
    expect(r.calls[0]!.url).toBe('/api/v1/support-requests/id1/messages');
    expect(header(r.calls[0]!.init, 'If-Match')).toBeNull();
    expect(r.calls[1]!.url).toBe('/api/v1/support-requests/id1/close');
    expect(header(r.calls[1]!.init, 'If-Match')).toBe('"3"');
    expect(header(r.calls[1]!.init, 'X-XSRF-TOKEN')).toBe('csrf-tok');
  });
});
