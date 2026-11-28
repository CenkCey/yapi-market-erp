import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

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

const category = { categoryId: 3, name: 'Vida', attributes: [], etag: '"c1"' };
const definition = {
  attributeDefinitionId: 9, categoryId: 3, key: 'boy', name: 'Boy', type: 'OPTION', isRequired: false, options: [], etag: '"d1"',
};

describe('ApiClient categories and attribute definitions', () => {
  it('getCategory returns the ETag', async () => {
    const { calls, client } = recorder(() => json(200, category, { ETag: '"c1"' }));
    const result = await client.getCategory(3);
    expect(calls[0]!.url).toBe('/api/v1/categories/3');
    expect(result.etag).toBe('"c1"');
  });

  it('createCategory returns Location and posts with csrf', async () => {
    const { calls, client } = recorder(() => json(201, category, { ETag: '"c1"', Location: '/api/v1/categories/3' }));
    const result = await client.createCategory({ name: 'Vida' });
    expect(calls[0]!.headers['X-XSRF-TOKEN']).toBe('csrf-tok');
    expect(result.location).toBe('/api/v1/categories/3');
  });

  it('updateCategory sends If-Match', async () => {
    const { calls, client } = recorder(() => json(200, category, { ETag: '"c2"' }));
    await client.updateCategory(3, { name: 'Vida 2' }, '"c1"');
    expect(`${calls[0]!.init.method} ${calls[0]!.url}`).toBe('PUT /api/v1/categories/3');
    expect(calls[0]!.headers['If-Match']).toBe('"c1"');
  });

  it('createAttributeDefinition posts under the category without If-Match', async () => {
    const { calls, client } = recorder(() => json(201, definition, { ETag: '"d1"' }));
    const result = await client.createAttributeDefinition(3, { key: 'boy', name: 'Boy', type: 'OPTION', isRequired: false });
    expect(calls[0]!.url).toBe('/api/v1/categories/3/attributes');
    expect(calls[0]!.headers['If-Match']).toBeUndefined();
    expect(result.etag).toBe('"d1"');
  });

  it('updateAttributeDefinition and replaceAttributeOptions send If-Match to their own paths', async () => {
    const { calls, client } = recorder(() => json(200, definition, { ETag: '"d2"' }));
    await client.updateAttributeDefinition(9, { name: 'Boy', type: 'OPTION', isRequired: true }, '"d1"');
    await client.replaceAttributeOptions(9, { options: [{ optionId: null, value: '50 mm', isActive: true }] }, '"d2"');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual([
      'PUT /api/v1/attribute-definitions/9',
      'PUT /api/v1/attribute-definitions/9/options',
    ]);
    expect(calls.map((c) => c.headers['If-Match'])).toEqual(['"d1"', '"d2"']);
  });

  it('replaceVariantAttributes puts the complete set with If-Match', async () => {
    const { calls, client } = recorder(() => json(200, { variantId: 10001, attributeValues: [] }, { ETag: '"v3"' }));
    const result = await client.replaceVariantAttributes(10001, { values: [{ attributeDefinitionId: 9, optionId: 4, value: null }] }, '"v2"');
    expect(`${calls[0]!.init.method} ${calls[0]!.url}`).toBe('PUT /api/v1/variants/10001/attributes');
    expect(calls[0]!.headers['If-Match']).toBe('"v2"');
    expect(calls[0]!.init.body).toBe('{"values":[{"attributeDefinitionId":9,"optionId":4,"value":null}]}');
    expect(result.etag).toBe('"v3"');
  });

  it('shelf operations use their own paths, If-Match and csrf', async () => {
    const shelf = { shelfId: 5, code: 'A1', name: 'Raf', isActive: true, etag: '"s1"' };
    const { calls, client } = recorder(() => json(200, shelf, { ETag: '"s2"' }));
    await client.createShelf({ code: 'A1', name: 'Raf' });
    await client.updateShelf(5, { code: 'A1', name: 'Raf 2' }, '"s1"');
    await client.deactivateShelf(5, '"s2"');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual(['POST /api/v1/shelves', 'PUT /api/v1/shelves/5', 'POST /api/v1/shelves/5/deactivate']);
    expect(calls.map((c) => c.headers['If-Match'])).toEqual([undefined, '"s1"', '"s2"']);
  });

  it('listShelves and listVariantShelfAssignments are plain GETs', async () => {
    const { calls, client } = recorder(() => json(200, { items: [], totalCount: 0, page: 1, pageSize: 20 }));
    await client.listShelves({ isActive: true, sort: '-code' });
    await client.listVariantShelfAssignments(10001);
    expect(calls.map((c) => c.url)).toEqual(['/api/v1/shelves?isActive=true&sort=-code', '/api/v1/variants/10001/shelf-assignments']);
  });

  it('shelf assignment and stock policy are variant PUTs with If-Match', async () => {
    const { calls, client } = recorder(() => json(200, { variantId: 10001 }, { ETag: '"v4"' }));
    await client.replaceVariantShelfAssignment(10001, { shelfId: null }, '"v3"');
    await client.replaceVariantStockPolicy(10001, { shelfMinimum: '2.000', shelfRequestQuantity: '10.000', warehouseMinimum: null, targetStock: null }, '"v4"');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual(['PUT /api/v1/variants/10001/shelf-assignment', 'PUT /api/v1/variants/10001/stock-policy']);
    expect(calls.map((c) => c.headers['If-Match'])).toEqual(['"v3"', '"v4"']);
  });

  it('rejects out-of-range ids before any request', () => {
    const { calls, client } = recorder(() => json(200, category));
    expect(() => client.getCategory(0)).toThrow(RangeError);
    expect(() => client.replaceAttributeOptions(2147483648, { options: [] }, '"e"')).toThrow(RangeError);
    expect(calls).toHaveLength(0);
  });
});
