import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';
import { ApiError } from './errors';

const sale = {
  saleId: 9001,
  status: 'COMPLETED',
  lines: [],
  createdAt: '2026-11-11T10:00:00Z',
  createdBy: { userId: 'u', displayName: 'Ayşe Kaya' },
  cancelledAt: null,
  cancelledBy: null,
  cancelReason: null,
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

describe('sales client (contract 0.5.6)', () => {
  it('createSale posts the lines with Idempotency-Key and returns ETag and Location', async () => {
    const { calls, fetchFn } = recorder(() => json(201, sale, { ETag: '"s1"', Location: '/api/v1/sales/9001' }));
    const created = await client(fetchFn).createSale([{ variantId: 10234, quantity: '2.000' }], 'key-1');
    expect(created.etag).toBe('"s1"');
    expect(created.location).toBe('/api/v1/sales/9001');
    expect(calls[0]!.url).toBe('/api/v1/sales');
    expect(calls[0]!.init.method).toBe('POST');
    expect(calls[0]!.headers).toMatchObject({ 'Idempotency-Key': 'key-1', 'X-XSRF-TOKEN': 'csrf-tok' });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ lines: [{ variantId: 10234, quantity: '2.000' }] });
  });

  it('cancelSale sends reason, If-Match and Idempotency-Key', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { ...sale, status: 'CANCELLED' }, { ETag: '"s2"' }));
    const cancelled = await client(fetchFn).cancelSale(9001, 'Yanlış giriş', '"s1"', 'key-2');
    expect(cancelled.value.status).toBe('CANCELLED');
    expect(calls[0]!.url).toBe('/api/v1/sales/9001/cancel');
    expect(calls[0]!.headers).toMatchObject({ 'If-Match': '"s1"', 'Idempotency-Key': 'key-2' });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ reason: 'Yanlış giriş' });
  });

  it('getSale reads the ETag; listSales passes the query', async () => {
    const one = recorder(() => json(200, sale, { ETag: '"s1"' }));
    expect((await client(one.fetchFn).getSale(9001)).etag).toBe('"s1"');
    expect(one.calls[0]!.url).toBe('/api/v1/sales/9001');
    const list = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await client(list.fetchFn).listSales({ status: 'CANCELLED', sort: '-saleId' });
    expect(list.calls[0]!.url).toContain('/api/v1/sales?');
    expect(list.calls[0]!.url).toContain('status=CANCELLED');
  });

  it('rejects a malformed sale id before any request', () => {
    const { fetchFn } = recorder(() => json(200, sale));
    expect(() => client(fetchFn).getSale(0)).toThrow(RangeError);
    expect(fetchFn).not.toHaveBeenCalled();
  });

  it('surfaces INSUFFICIENT_STOCK as ApiError with the code', async () => {
    const { fetchFn } = recorder(
      () => new Response(JSON.stringify({ type: 'u', title: 't', status: 409, detail: 'd', traceId: 'x', code: 'INSUFFICIENT_STOCK' }), {
        status: 409,
        headers: { 'Content-Type': 'application/problem+json' },
      }),
    );
    const error = await client(fetchFn).createSale([{ variantId: 1, quantity: '1' }], 'k').catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).code).toBe('INSUFFICIENT_STOCK');
  });
});
