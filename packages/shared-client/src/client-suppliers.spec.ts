import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

function json(status: number, body: unknown, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function recorder() {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return json(200, { supplierId: 5, items: [] }, { ETag: '"s2"' });
  });
  return { calls, c: new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' }) };
}

describe('supplier client (contract 0.5.12)', () => {
  it('writes use If-Match and CSRF, no Idempotency-Key', async () => {
    const { calls, c } = recorder();
    const body = { code: 'T1', name: 'N', contactName: null, phone: null, email: null, address: null };
    await c.createSupplier(body);
    await c.updateSupplier(5, body, '"s1"');
    await c.deactivateSupplier(5, '"s1"');
    await c.replaceVariantSuppliers(10001, { suppliers: [{ supplierId: 5, isDefault: true }] }, '"v1"');
    expect(calls.map((x) => [x.init.method, x.url])).toEqual([
      ['POST', '/api/v1/suppliers'],
      ['PUT', '/api/v1/suppliers/5'],
      ['POST', '/api/v1/suppliers/5/deactivate'],
      ['PUT', '/api/v1/variants/10001/suppliers'],
    ]);
    calls.forEach((x) => {
      expect(x.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
      expect(x.headers['Idempotency-Key']).toBeUndefined();
    });
    expect(calls[0]!.headers['If-Match']).toBeUndefined();
    expect(calls[1]!.headers['If-Match']).toBe('"s1"');
    expect(calls[3]!.headers['If-Match']).toBe('"v1"');
    expect(JSON.parse(calls[3]!.init.body as string)).toEqual({ suppliers: [{ supplierId: 5, isDefault: true }] });
  });

  it('reads pass the query and return the ETag', async () => {
    const { calls, c } = recorder();
    await c.listSuppliers({ isActive: true, sort: '-name' });
    expect(calls[0]!.url).toContain('isActive=true');
    expect(calls[0]!.url).toContain('sort=-name');
    expect((await c.getSupplier(5)).etag).toBe('"s2"');
    expect((await c.getVariantSuppliers(10001)).etag).toBe('"s2"');
    expect(calls[2]!.url).toBe('/api/v1/variants/10001/suppliers');
  });
});
