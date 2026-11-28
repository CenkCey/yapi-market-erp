import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

function recorder() {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return new Response(JSON.stringify({ purchaseOrderId: 5, items: [] }), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"o2"' } });
  });
  return { calls, c: new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' }) };
}

describe('purchase order client (contract 0.5.14)', () => {
  it('create sends Idempotency-Key and CSRF, no If-Match', async () => {
    const { calls, c } = recorder();
    const lines = [{ procurementRequestId: 9, quantity: '30.000', version: '"p1"' }];
    expect((await c.createPurchaseOrder(7, lines, 'key-1')).etag).toBe('"o2"');
    expect([calls[0]!.init.method, calls[0]!.url]).toEqual(['POST', '/api/v1/purchase-orders']);
    expect(calls[0]!.headers['Idempotency-Key']).toBe('key-1');
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(calls[0]!.headers['If-Match']).toBeUndefined();
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ supplierId: 7, lines });
  });

  it('close sends If-Match, Idempotency-Key and CSRF', async () => {
    const { calls, c } = recorder();
    await c.closePurchaseOrder(5, 'gelmiyor', '"o1"', 'key-2');
    expect([calls[0]!.init.method, calls[0]!.url]).toEqual(['POST', '/api/v1/purchase-orders/5/close']);
    expect(calls[0]!.headers['If-Match']).toBe('"o1"');
    expect(calls[0]!.headers['Idempotency-Key']).toBe('key-2');
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ reason: 'gelmiyor' });
  });

  it('list repeats status, get reads the ETag, a bad id throws', async () => {
    const { calls, c } = recorder();
    await c.listPurchaseOrders({ status: ['SUBMITTED', 'PARTIALLY_RECEIVED'], supplierId: 7 });
    expect(calls[0]!.url).toContain('status=SUBMITTED&status=PARTIALLY_RECEIVED');
    expect(calls[0]!.url).toContain('supplierId=7');
    expect((await c.getPurchaseOrder(5)).etag).toBe('"o2"');
    expect(() => c.getPurchaseOrder(0)).toThrow(RangeError);
    expect(() => c.closePurchaseOrder(0, 'r', '"e"', 'k')).toThrow(RangeError);
  });
});

describe('goods receipt client (contract 0.5.15)', () => {
  it('sends If-Match, Idempotency-Key, CSRF and omits an absent note', async () => {
    const { calls, c } = recorder();
    const lines = [{ lineId: 3, acceptedQuantity: '2.000', rejectedQuantity: '0.000' }];
    await c.createGoodsReceipt(5, lines, '"o1"', 'key-3');
    expect([calls[0]!.init.method, calls[0]!.url]).toEqual(['POST', '/api/v1/purchase-orders/5/receipts']);
    expect(calls[0]!.headers['If-Match']).toBe('"o1"');
    expect(calls[0]!.headers['Idempotency-Key']).toBe('key-3');
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ lines });
    await c.createGoodsReceipt(5, lines, '"o1"', 'key-4', 'irsaliye 7');
    expect(JSON.parse(calls[1]!.init.body as string)).toEqual({ note: 'irsaliye 7', lines });
    expect(() => c.createGoodsReceipt(0, lines, '"e"', 'k')).toThrow(RangeError);
  });
});

describe('shipment client (contract 0.5.16)', () => {
  it('PUTs the shipment with If-Match and CSRF, no Idempotency-Key', async () => {
    const { calls, c } = recorder();
    await c.setPurchaseOrderShipment(5, 'IN_TRANSIT', '2026-12-01', '"o1"');
    expect([calls[0]!.init.method, calls[0]!.url]).toEqual(['PUT', '/api/v1/purchase-orders/5/shipment']);
    expect(calls[0]!.headers['If-Match']).toBe('"o1"');
    expect(calls[0]!.headers['Idempotency-Key']).toBeUndefined();
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ shipmentStatus: 'IN_TRANSIT', expectedDeliveryDate: '2026-12-01' });
    expect(() => c.setPurchaseOrderShipment(0, 'IN_TRANSIT', null, '"e"')).toThrow(RangeError);
  });
});

describe('dashboard client (contract 0.5.17/0.5.18)', () => {
  it('GETs the summary', async () => {
    const { calls, c } = recorder();
    await c.getDashboardSummary();
    expect([calls[0]!.init.method, calls[0]!.url]).toEqual(['GET', '/api/v1/dashboard/summary']);
  });
});
