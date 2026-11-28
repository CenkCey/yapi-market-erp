import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

const count = {
  stockCountId: 8001,
  status: 'SUBMITTED',
  lines: [],
  createdAt: '2026-11-11T10:00:00Z',
  createdBy: { userId: 'u', displayName: 'Ayşe Kaya' },
  closedAt: null,
  closedBy: null,
};

function json(status: number, body: unknown, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function recorder(respond: () => Response) {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return respond();
  });
  return { calls, fetchFn };
}

const client = (fetchFn: unknown) => new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' });

describe('stock count client (contract 0.5.7)', () => {
  it('createStockCount posts lines with Idempotency-Key and returns ETag and Location', async () => {
    const { calls, fetchFn } = recorder(() => json(201, count, { ETag: '"c1"', Location: '/api/v1/stock-counts/8001' }));
    const line = { variantId: 10234, location: 'WAREHOUSE', countedQuantity: '5.000', reason: 'COUNT' } as const;
    const created = await client(fetchFn).createStockCount([line], 'key-1');
    expect(created.etag).toBe('"c1"');
    expect(created.location).toBe('/api/v1/stock-counts/8001');
    expect(calls[0]!.url).toBe('/api/v1/stock-counts');
    expect(calls[0]!.headers).toMatchObject({ 'Idempotency-Key': 'key-1', 'X-XSRF-TOKEN': 'csrf-tok' });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ lines: [line] });
  });

  it('approveStockCount sends If-Match and Idempotency-Key', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { ...count, status: 'APPROVED' }, { ETag: '"c2"' }));
    const approved = await client(fetchFn).approveStockCount(8001, '"c1"', 'key-2');
    expect(approved.value.status).toBe('APPROVED');
    expect(calls[0]!.url).toBe('/api/v1/stock-counts/8001/approve');
    expect(calls[0]!.headers).toMatchObject({ 'If-Match': '"c1"', 'Idempotency-Key': 'key-2' });
  });

  it('reject and cancel send If-Match only', async () => {
    for (const [method, action] of [['rejectStockCount', 'reject'], ['cancelStockCount', 'cancel']] as const) {
      const { calls, fetchFn } = recorder(() => json(200, count, { ETag: '"c3"' }));
      await client(fetchFn)[method](8001, '"c1"');
      expect(calls[0]!.url).toBe(`/api/v1/stock-counts/8001/${action}`);
      expect(calls[0]!.headers).toMatchObject({ 'If-Match': '"c1"' });
      expect(calls[0]!.headers['Idempotency-Key']).toBeUndefined();
    }
  });

  it('getStockCount reads the ETag, listStockCounts passes the query, a bad id throws', async () => {
    const one = recorder(() => json(200, count, { ETag: '"c1"' }));
    expect((await client(one.fetchFn).getStockCount(8001)).etag).toBe('"c1"');
    const list = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await client(list.fetchFn).listStockCounts({ status: 'SUBMITTED', createdBy: 'me' });
    expect(list.calls[0]!.url).toContain('/api/v1/stock-counts?');
    expect(list.calls[0]!.url).toContain('status=SUBMITTED');
    expect(list.calls[0]!.url).toContain('createdBy=me');
    expect(() => client(one.fetchFn).getStockCount(0)).toThrow(RangeError);
  });
});
