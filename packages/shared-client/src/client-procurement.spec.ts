import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

function json(status: number, body: unknown, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function recorder() {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return json(200, { procurementRequestId: 9, items: [] }, { ETag: '"p2"' });
  });
  return { calls, c: new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' }) };
}

describe('procurement client (contract 0.5.13)', () => {
  it('writes send If-Match and CSRF, no Idempotency-Key', async () => {
    const { calls, c } = recorder();
    await c.changeProcurementQuantity(9, '30.000', '"p1"');
    await c.changeProcurementSupplier(9, null, '"p1"');
    await c.rejectProcurementRequest(9, 'gereksiz', '"p1"');
    expect(calls.map((x) => [x.init.method, x.url])).toEqual([
      ['PUT', '/api/v1/procurement-requests/9/quantity'],
      ['PUT', '/api/v1/procurement-requests/9/supplier'],
      ['POST', '/api/v1/procurement-requests/9/reject'],
    ]);
    calls.forEach((x) => {
      expect(x.headers['If-Match']).toBe('"p1"');
      expect(x.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
      expect(x.headers['Idempotency-Key']).toBeUndefined();
    });
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ quantity: '30.000' });
    expect(JSON.parse(calls[1]!.init.body as string)).toEqual({ supplierId: null });
    expect(JSON.parse(calls[2]!.init.body as string)).toEqual({ reason: 'gereksiz' });
  });

  it('list sends a repeated status, get reads the ETag, a bad id throws', async () => {
    const { calls, c } = recorder();
    await c.listProcurementRequests({ status: ['PENDING_APPROVAL', 'REJECTED'], variantId: 10001 });
    expect(calls[0]!.url).toContain('status=PENDING_APPROVAL&status=REJECTED');
    expect(calls[0]!.url).toContain('variantId=10001');
    expect((await c.getProcurementRequest(9)).etag).toBe('"p2"');
    expect(() => c.getProcurementRequest(0)).toThrow(RangeError);
  });
});
