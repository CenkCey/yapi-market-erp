import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';
import { ApiError, InvalidResponseError } from './errors';

function json(status: number, body: unknown, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function recorder(respond: () => Response) {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return respond();
  });
  return { calls, client: new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' }) };
}

const family = { productFamilyId: 4, name: 'Vida', brand: null, category: { categoryId: 1, name: 'Bağlantı' }, etag: '"f1"' };
const variant = { variantId: 10003, sku: 'V-1', salesPrice: '12.50', isActive: true };

describe('ApiClient catalog writes', () => {
  it('createBrand posts the body with csrf and returns the ETag', async () => {
    const { calls, client } = recorder(() => json(201, { brandId: 2, name: 'Bosch', etag: '"b1"' }, { ETag: '"b1"' }));
    const result = await client.createBrand({ name: 'Bosch' });
    expect(calls[0]!.url).toBe('/api/v1/brands');
    expect(calls[0]!.init.method).toBe('POST');
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(calls[0]!.init.body).toBe('{"name":"Bosch"}');
    expect(result.etag).toBe('"b1"');
  });

  it('updateBrand sends If-Match', async () => {
    const { calls, client } = recorder(() => json(200, { brandId: 2, name: 'B', etag: '"b2"' }, { ETag: '"b2"' }));
    await client.updateBrand(2, { name: 'B' }, '"b1"');
    expect(calls[0]!.url).toBe('/api/v1/brands/2');
    expect(calls[0]!.init.method).toBe('PUT');
    expect(calls[0]!.headers['If-Match']).toBe('"b1"');
  });

  it('createProductFamily returns Location and ETag', async () => {
    const { client } = recorder(() => json(201, family, { ETag: '"f1"', Location: '/api/v1/product-families/4' }));
    const result = await client.createProductFamily({ name: 'Vida', categoryId: 1, brandId: null });
    expect(result.location).toBe('/api/v1/product-families/4');
    expect(result.etag).toBe('"f1"');
  });

  it('getProductFamily and updateProductFamily use the family path', async () => {
    const { calls, client } = recorder(() => json(200, family, { ETag: '"f2"' }));
    await client.getProductFamily(4);
    await client.updateProductFamily(4, { name: 'Vida', categoryId: 1, brandId: 2 }, '"f1"');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual(['GET /api/v1/product-families/4', 'PUT /api/v1/product-families/4']);
    expect(calls[1]!.headers['If-Match']).toBe('"f1"');
  });

  it('createVariant posts under the family and returns Location', async () => {
    const { calls, client } = recorder(() => json(201, variant, { ETag: '"v1"', Location: '/api/v1/variants/10003' }));
    const result = await client.createVariant(4, { sku: 'V-1', unitId: 1, salesPrice: '12.50' });
    expect(calls[0]!.url).toBe('/api/v1/product-families/4/variants');
    expect(result.location).toBe('/api/v1/variants/10003');
  });

  it('updateVariant, activate and deactivate send If-Match and no Idempotency-Key', async () => {
    const { calls, client } = recorder(() => json(200, variant, { ETag: '"v2"' }));
    await client.updateVariant(10003, { sku: 'V-1', unitId: 1, salesPrice: '13.00' }, '"v1"');
    await client.activateVariant(10003, '"v2"');
    await client.deactivateVariant(10003, '"v2"');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual([
      'PUT /api/v1/variants/10003',
      'POST /api/v1/variants/10003/activate',
      'POST /api/v1/variants/10003/deactivate',
    ]);
    expect(calls.every((c) => c.headers['If-Match'] !== undefined)).toBe(true);
    expect(calls.every((c) => c.headers['Idempotency-Key'] === undefined)).toBe(true);
  });

  it('getVariantVersioned returns the variant-wide ETag', async () => {
    const { client } = recorder(() => json(200, variant, { ETag: '"v9"' }));
    expect((await client.getVariantVersioned(10003)).etag).toBe('"v9"');
  });

  it('a write response without ETag is an invalid response', async () => {
    const { client } = recorder(() => json(200, variant));
    await expect(client.activateVariant(1, '"v"')).rejects.toBeInstanceOf(InvalidResponseError);
  });

  it('surfaces problem codes such as DUPLICATE_VALUE', async () => {
    const body = { type: 't', title: 't', status: 409, detail: 'd', traceId: 'x', code: 'DUPLICATE_VALUE' };
    const { client } = recorder(() => new Response(JSON.stringify(body), { status: 409, headers: { 'Content-Type': 'application/problem+json' } }));
    const error = await client.createBrand({ name: 'X' }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).code).toBe('DUPLICATE_VALUE');
  });

  it('rejects out-of-range ids before any request', () => {
    const { calls, client } = recorder(() => json(200, variant));
    expect(() => client.updateBrand(0, { name: 'x' }, '"e"')).toThrow(RangeError);
    expect(() => client.activateVariant(2147483648, '"e"')).toThrow(RangeError);
    expect(calls).toHaveLength(0);
  });
});
