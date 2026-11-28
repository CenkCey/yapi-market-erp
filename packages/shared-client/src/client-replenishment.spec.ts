import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

const request = { replenishmentRequestId: 7001, status: 'CREATED', quantity: '10.000', events: [] };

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

describe('replenishment client (contract 0.5.9-0.5.11)', () => {
  it('changeReplenishmentQuantity PUTs the quantity with If-Match and CSRF', async () => {
    const { calls, fetchFn } = recorder(() => json(200, request, { ETag: '"r2"' }));
    const changed = await client(fetchFn).changeReplenishmentQuantity(7001, '12.000', '"r1"');
    expect(changed.etag).toBe('"r2"');
    expect(calls[0]!.url).toBe('/api/v1/replenishment-requests/7001/quantity');
    expect(calls[0]!.init.method).toBe('PUT');
    expect(calls[0]!.headers).toMatchObject({ 'If-Match': '"r1"', 'X-XSRF-TOKEN': 'csrf-tok' });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ quantity: '12.000' });
  });

  it('cancelReplenishmentRequest POSTs the reason with If-Match', async () => {
    const { calls, fetchFn } = recorder(() => json(200, { ...request, status: 'CANCELLED' }, { ETag: '"r3"' }));
    await client(fetchFn).cancelReplenishmentRequest(7001, 'gereksiz', '"r1"');
    expect(calls[0]!.url).toBe('/api/v1/replenishment-requests/7001/cancel');
    expect(calls[0]!.init.method).toBe('POST');
    expect(calls[0]!.headers).toMatchObject({ 'If-Match': '"r1"', 'X-XSRF-TOKEN': 'csrf-tok' });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ reason: 'gereksiz' });
  });

  it('get reads the ETag, list passes the query, a bad id throws', async () => {
    const one = recorder(() => json(200, request, { ETag: '"r1"' }));
    expect((await client(one.fetchFn).getReplenishmentRequest(7001)).etag).toBe('"r1"');
    const list = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await client(list.fetchFn).listReplenishmentRequests({ status: 'CREATED' });
    expect(list.calls[0]!.url).toContain('/api/v1/replenishment-requests?');
    expect(list.calls[0]!.url).toContain('status=CREATED');
    expect(() => client(one.fetchFn).getReplenishmentRequest(0)).toThrow(RangeError);
  });

  it('prepare, hold and ship send If-Match and Idempotency-Key (POST, CSRF)', async () => {
    const { calls, fetchFn } = recorder(() => json(200, request, { ETag: '"r4"' }));
    const c = client(fetchFn);
    await c.prepareReplenishmentRequest(7001, '"r1"', 'k1');
    await c.holdReplenishmentRequest(7001, 'depo sayımı', '"r1"', 'k2');
    await c.createReplenishmentShipment(7001, '4.000', '"r1"', 'k3');
    expect(calls.map((x) => x.url)).toEqual([
      '/api/v1/replenishment-requests/7001/prepare',
      '/api/v1/replenishment-requests/7001/hold',
      '/api/v1/replenishment-requests/7001/shipments',
    ]);
    calls.forEach((x, i) => {
      expect(x.init.method).toBe('POST');
      expect(x.headers).toMatchObject({ 'If-Match': '"r1"', 'Idempotency-Key': `k${i + 1}`, 'X-XSRF-TOKEN': 'csrf-tok' });
    });
    expect(calls[0]!.init.body).toBeUndefined();
    expect(JSON.parse(calls[1]!.init.body as string)).toEqual({ reason: 'depo sayımı' });
    expect(JSON.parse(calls[2]!.init.body as string)).toEqual({ quantity: '4.000' });
  });

  it('receive, resolve and cancel-remainder send If-Match and Idempotency-Key; shipment list and read use the shipment path', async () => {
    const { calls, fetchFn } = recorder(() => json(200, request, { ETag: '"s2"' }));
    const c = client(fetchFn);
    await c.receiveReplenishmentShipment(3001, '3.000', '"s1"', 'k1');
    await c.resolveReplenishmentShipment(3001, 'WRITE_OFF', 'kayıp', '"s1"', 'k2');
    await c.cancelReplenishmentRemainder(7001, 'vazgeçildi', '"r1"', 'k3');
    expect(calls.map((x) => x.url)).toEqual([
      '/api/v1/replenishment-shipments/3001/receive',
      '/api/v1/replenishment-shipments/3001/resolve',
      '/api/v1/replenishment-requests/7001/cancel-remainder',
    ]);
    calls.forEach((x, i) => {
      expect(x.init.method).toBe('POST');
      expect(x.headers).toMatchObject({ 'If-Match': '"s1"'.replace('s1', i === 2 ? 'r1' : 's1'), 'Idempotency-Key': `k${i + 1}`, 'X-XSRF-TOKEN': 'csrf-tok' });
    });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ receivedQuantity: '3.000' });
    expect(JSON.parse(calls[1]!.init.body as string)).toEqual({ resolution: 'WRITE_OFF', reason: 'kayıp' });
    expect(JSON.parse(calls[2]!.init.body as string)).toEqual({ reason: 'vazgeçildi' });
    const list = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await client(list.fetchFn).listReplenishmentShipments({ status: ['IN_TRANSIT', 'DISCREPANCY'], requestId: 7001 });
    expect(list.calls[0]!.url).toContain('status=IN_TRANSIT&status=DISCREPANCY');
    expect(list.calls[0]!.url).toContain('requestId=7001');
    const one = recorder(() => json(200, { shipmentId: 3001 }, { ETag: '"s9"' }));
    expect((await client(one.fetchFn).getReplenishmentShipment(3001)).etag).toBe('"s9"');
    expect(() => client(one.fetchFn).getReplenishmentShipment(0)).toThrow(RangeError);
  });

  it('list sends a repeated status parameter and variantId', async () => {
    const list = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await client(list.fetchFn).listReplenishmentRequests({ status: ['CREATED', 'ON_HOLD'], variantId: 10001 });
    expect(list.calls[0]!.url).toContain('status=CREATED&status=ON_HOLD');
    expect(list.calls[0]!.url).toContain('variantId=10001');
  });
});
