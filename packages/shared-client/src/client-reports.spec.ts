import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';

function recorder() {
  const calls: { url: string; init: RequestInit }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init });
    return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  return { calls, fetchFn };
}

const client = (fetchFn: unknown) => new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' });

describe('sales report client (contract 0.5.22)', () => {
  it('maps every report to its path and query', async () => {
    const r = recorder();
    const c = client(r.fetchFn);
    await c.getSalesSummaryReport({ from: '2026-11-01', to: '2026-12-01', granularity: 'week' });
    await c.getTopVariantsReport({ from: '2026-11-01', to: '2026-12-01', sort: '-revenue', limit: 10, categoryId: 3 });
    await c.getSalesByGroupReport({ from: '2026-11-01', to: '2026-12-01', dimension: 'brand' });
    await c.getShelfCoverReport({ from: '2026-11-01', to: '2026-12-01', sort: '-daysOfCover', page: 2, pageSize: 50 });
    expect(r.calls.map((x) => x.url)).toEqual([
      '/api/v1/reports/sales/summary?from=2026-11-01&to=2026-12-01&granularity=week',
      '/api/v1/reports/sales/top-variants?from=2026-11-01&to=2026-12-01&sort=-revenue&limit=10&categoryId=3',
      '/api/v1/reports/sales/by-group?from=2026-11-01&to=2026-12-01&dimension=brand',
      '/api/v1/reports/shelf-cover?from=2026-11-01&to=2026-12-01&sort=-daysOfCover&page=2&pageSize=50',
    ]);
    expect(r.calls.every((x) => x.init.method === 'GET')).toBe(true);
  });

  it('passes the listSales date filters', async () => {
    const r = recorder();
    await client(r.fetchFn).listSales({ from: '2026-11-01', to: '2026-11-08', status: 'COMPLETED' });
    expect(r.calls[0]!.url).toBe('/api/v1/sales?from=2026-11-01&to=2026-11-08&status=COMPLETED');
  });
});
