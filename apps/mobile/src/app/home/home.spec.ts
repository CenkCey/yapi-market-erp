import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ApiClient, ApiError, DashboardSummary, DashboardUrgentItem } from '@yapi/shared-client';
import { PENDING_KV } from '../receive/pending-receive';
import { SessionService } from '../core/session.service';
import { NavBadgesService } from '../shell/nav-badges';
import { HomeComponent, urgentTarget } from './home';

const homeMem = new Map<string, string>();
const homeKv = { get: async (k: string) => homeMem.get(k) ?? null, set: async (k: string, v: string) => void homeMem.set(k, v) };
const PK = 'yapi.pendingReceive.v1';
// Fakes only (fake ApiClient): NOT device/simulator verification.
const item = (kind: string, variantId: number | null = 7): DashboardUrgentItem => ({ kind, targetId: 99, variantId, sku: 'SKU-' + variantId, label: 'Etiket ' + kind, since: new Date().toISOString() });
const summary = (items: DashboardUrgentItem[] = []): DashboardSummary => ({
  storeDate: '2026-11-19', criticalShelfSkus: 3, criticalWarehouseSkus: 2, openReplenishmentRequests: 4, pendingProcurementRequests: 5, openPurchaseOrders: 6,
  expectedReceipts: 8, todaySalesCount: 11, todaySalesTotal: '98765.00', urgent: { items, totalCount: items.length },
  recentMovements: [{ movementId: 1, reference: 'MOVE-SECRET' } as never],
});

async function setup(permissions: string[], getDashboardSummary: unknown, listShipments: unknown = vi.fn().mockResolvedValue({ items: [], totalCount: 12 })) {
  TestBed.configureTestingModule({
    providers: [provideRouter([]), { provide: PENDING_KV, useValue: homeKv }, { provide: ApiClient, useValue: { getDashboardSummary, listReplenishmentShipments: listShipments } }],
  });
  (TestBed.inject(SessionService) as unknown as { userSignal: { set(v: unknown): void } }).userSignal.set({ userId: '1', userName: 'a', displayName: 'A', roles: [], permissions });
  const fixture = TestBed.createComponent(HomeComponent);
  const el = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    fixture.detectChanges();
  };
  fixture.detectChanges();
  await settle();
  return { el, fixture, settle, listShipments };
}

describe('urgentTarget', () => {
  it('web-only kinds open the product with a Web tag when the variant is known, else a plain tagged row', () => {
    for (const k of ['REPLENISHMENT_TO_PREPARE', 'REPLENISHMENT_DISCREPANCY', 'STOCK_COUNT_APPROVAL', 'PROCUREMENT_APPROVAL', 'RECEIPT_OVERDUE', 'RECEIPT_EXPECTED']) {
      expect(urgentTarget({ kind: k, variantId: 7 })).toEqual({ link: ['/urun', 7], webTag: true });
      expect(urgentTarget({ kind: k, variantId: null })).toEqual({ link: null, webTag: true });
    }
  });
  it('to-receive opens /teslim-al/:targetId, falls back to /teslim-al; unknown kind never links', () => {
    expect(urgentTarget({ kind: 'REPLENISHMENT_TO_RECEIVE', variantId: 7, targetId: 33 })).toEqual({ link: ['/teslim-al', 33], webTag: false });
    expect(urgentTarget({ kind: 'REPLENISHMENT_TO_RECEIVE', variantId: null, targetId: 0 })).toEqual({ link: ['/teslim-al'], webTag: false });
    expect(urgentTarget({ kind: 'REPLENISHMENT_TO_RECEIVE', variantId: 7 })).toEqual({ link: ['/teslim-al'], webTag: false });
    expect(urgentTarget({ kind: 'FUTURE_KIND', variantId: 7 })).toEqual({ link: null, webTag: false });
    expect(urgentTarget({ kind: 'REPLENISHMENT_TO_RECEIVE', variantId: 7, targetId: 33 }, false)).toEqual({ link: null, webTag: false });
  });
});

describe('HomeComponent', () => {
  it('pending-receive banner keeps its link role (no role=status override)', async () => {
    homeMem.set(PK, JSON.stringify([{ v: 1, userId: '1', shipmentId: 5, key: 'k', receivedQuantity: '1.000', ifMatch: '"e"', createdAt: Date.now() }]));
    const { el } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    homeMem.clear();
    const a = el.querySelector('a.banner')!;
    expect(a.getAttribute('role')).toBeNull();
  });

  it('user menu has a Destek link only with Support.Submit', async () => {
    for (const [perms, expected] of [[['Replenishment.Edit', 'Support.Submit'], true], [['Replenishment.Edit'], false]] as const) {
      TestBed.resetTestingModule();
      const { el, settle } = await setup([...perms], vi.fn().mockResolvedValue(summary()));
      (el.querySelector('.av') as HTMLButtonElement).click();
      await settle();
      expect(!!el.querySelector('.menu a[href="/destek"]')).toBe(expected);
    }
  });

  it('rows with the same name get a SKU tail chip; the full SKU is one non-wrapping line', async () => {
    const mk = (sku: string, label: string): DashboardUrgentItem => ({ ...item('REPLENISHMENT_TO_RECEIVE', 7), sku, label });
    const { el } = await setup(['Replenishment.Receive', 'Stock.Read'], vi.fn().mockResolvedValue(summary([mk('BOY-IC-5L', 'Boya'), mk('BOY-IC-15L', 'Boya'), mk('VIDA-1', 'Vida')])));
    expect([...el.querySelectorAll('.chip-sku')].map((c) => c.textContent)).toEqual(['5L', '15L']);
    expect(el.querySelector('.row-meta .sku')!.textContent).toBe('BOY-IC-5L');
  });

  it('shows own unknown-outcome receive cards only', async () => {
    homeMem.set(PK, JSON.stringify([
      { v: 1, userId: '1', shipmentId: 5, key: 'k', receivedQuantity: '1.000', ifMatch: '"e"', createdAt: Date.now() },
      { v: 1, userId: '2', shipmentId: 6, key: 'k', receivedQuantity: '1.000', ifMatch: '"e"', createdAt: Date.now() },
    ]));
    const { el } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    homeMem.clear();
    expect(el.textContent).toContain('Sevkiyat 5: Sonucu bilinmiyor - Tekrar gönder');
    expect(el.textContent).not.toContain('Sevkiyat 6');
    expect(el.querySelector('a[href="/teslim-al/5"]')).not.toBeNull();
  });

  it('pending receive cards refresh when the screen is entered again', async () => {
    const { el, fixture, settle } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    expect(el.textContent).not.toContain('Sevkiyat 5');
    homeMem.set(PK, JSON.stringify([{ v: 1, userId: '1', shipmentId: 5, key: 'k', receivedQuantity: '1.000', ifMatch: '"e"', createdAt: Date.now() }]));
    fixture.componentInstance.ionViewWillEnter();
    await settle();
    homeMem.clear();
    expect(el.textContent).toContain('Sevkiyat 5: Sonucu bilinmiyor');
  });

  it('renders urgent rows in server order with label as data, Web tags and links', async () => {
    const items = [item('RECEIPT_OVERDUE', 3), item('REPLENISHMENT_TO_RECEIVE', 4), item('PROCUREMENT_APPROVAL', null)];
    const { el } = await setup(['Replenishment.Edit', 'Replenishment.Receive'], vi.fn().mockResolvedValue(summary(items)));
    const rows = Array.from(el.querySelectorAll('.urgent li'));
    expect(rows.map((r) => r.querySelector('.row-label')?.textContent)).toEqual(items.map((i) => i.label));
    expect(rows[0].querySelector('a')?.getAttribute('href')).toBe('/urun/3');
    expect(rows[0].querySelector('.web-tag')).not.toBeNull();
    expect(rows[1].querySelector('a')?.getAttribute('href')).toBe('/teslim-al/99');
    expect(rows[1].querySelector('.web-tag')).toBeNull();
    expect(rows[2].querySelector('a')).toBeNull();
    expect(rows[2].querySelector('.web-tag')).not.toBeNull();
  });

  it('without Replenishment.Receive a to-receive row is information only (no dead link)', async () => {
    const { el } = await setup(['Stock.Read'], vi.fn().mockResolvedValue(summary([item('REPLENISHMENT_TO_RECEIVE', 4)])));
    const row = el.querySelector('.urgent li')!;
    expect(row.querySelector('a')).toBeNull();
    expect(row.querySelector('.row-label')).not.toBeNull();
  });

  it('empty state, shelf tiles with IN_TRANSIT count, lookup action', async () => {
    const { el, listShipments } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    expect(el.textContent).toContain('Acil iş yok');
    expect(listShipments).toHaveBeenCalledWith({ status: 'IN_TRANSIT', pageSize: 1 });
    expect(Array.from(el.querySelectorAll('.tile')).map((t) => t.textContent?.replace(/\s+/g, ' ').trim())).toEqual([
      '3Kritik raf ürünü', '4Açık talep', '12Bekleyen teslimat',
    ]);
    expect(el.querySelector('a.primary-link')?.getAttribute('href')).toBe('/sorgula');
  });

  it('never renders sales totals or recent movements; non-shelf roles skip the shipments call', async () => {
    const { el, listShipments } = await setup(['Procurement.Approve'], vi.fn().mockResolvedValue(summary()));
    expect(el.textContent).not.toMatch(/98\.?765|11 satış|MOVE-SECRET|satış/i);
    expect(listShipments).not.toHaveBeenCalled();
    expect(el.querySelectorAll('.tile').length).toBe(3);
  });

  it('a failing shipments call shows a dash, not an error', async () => {
    const { el } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()), vi.fn().mockRejectedValue(new Error('x')));
    expect(el.textContent).toContain('—');
    expect(el.querySelector('.banner-error')).toBeNull();
  });

  it('403 shows the permission message without retry', async () => {
    const err = new ApiError(403, { code: 'FORBIDDEN', status: 403, title: 't', detail: 'd', type: 'x', traceId: 'z' });
    const { el } = await setup(['Replenishment.Edit'], vi.fn().mockRejectedValue(err));
    expect(el.querySelector('[role=alert]')?.textContent).toContain('yetkiniz yok');
    expect(el.querySelector('.retry')).toBeNull();
    expect(el.querySelector('a.primary-link')).not.toBeNull();
  });

  it('shows the stale label after 10 minutes', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    try {
      const { el, fixture, settle } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
      expect(el.querySelector('.stale')).toBeNull();
      vi.advanceTimersByTime(11 * 60 * 1000);
      await settle();
      expect(el.querySelector('.stale')).not.toBeNull();
      fixture.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('visible refresh button reloads', async () => {
    const get = vi.fn().mockResolvedValue(summary());
    const { el, settle } = await setup(['Replenishment.Edit'], get);
    (el.querySelector('.refresh') as HTMLButtonElement).click();
    await settle();
    expect(get).toHaveBeenCalledTimes(2);
  });

  it('null label and sku render a fallback label and no dangling dot', async () => {
    const it0 = { ...item('RECEIPT_OVERDUE', null), label: null, sku: null };
    const { el } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary([it0])));
    expect(el.querySelector('.row-label')?.textContent?.trim()).toBe('Adsız kayıt');
    expect(el.querySelector('.row-meta')?.textContent).not.toContain('·');
  });

  it('a role without tile permissions gets a hint and keeps the lookup action', async () => {
    const { el } = await setup(['Catalog.Read', 'Stock.Read'], vi.fn().mockResolvedValue(summary()));
    expect(el.querySelectorAll('.tile').length).toBe(0);
    expect(el.querySelector('.no-tiles')).not.toBeNull();
    expect(el.querySelector('a.primary-link')).not.toBeNull();
  });
});

describe('HomeComponent user button (ADR-053: the only logout)', () => {
  it('opens a menu with the name; Çıkış yap signs out', async () => {
    const { el, fixture } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    const logout = vi.spyOn(TestBed.inject(SessionService), 'logout').mockResolvedValue();
    const av = el.querySelector('button.av') as HTMLButtonElement;
    expect(av.textContent?.trim()).toBe('A');
    expect(av.getAttribute('aria-expanded')).toBe('false');
    av.click();
    fixture.detectChanges();
    expect(av.getAttribute('aria-expanded')).toBe('true');
    (el.querySelector('button.logout') as HTMLButtonElement).click();
    expect(logout).toHaveBeenCalled();
  });

  it('menu holds the theme picker', async () => {
    const { el, fixture } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    (el.querySelector('button.av') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect([...el.querySelectorAll('#user-menu [role="radio"]')].map((r) => r.textContent?.trim())).toEqual(['Sistem', 'Açık', 'Koyu']);
  });

  it('feeds dock badges from the dashboard it already loads (one summary and one shipment call)', async () => {
    const getSummary = vi.fn().mockResolvedValue(summary());
    const { listShipments } = await setup(['Replenishment.Edit'], getSummary);
    const badges = TestBed.inject(NavBadgesService);
    expect([badges.openRequests(), badges.inTransit()]).toEqual([4, 12]);
    expect(getSummary).toHaveBeenCalledTimes(1);
    expect(listShipments).toHaveBeenCalledTimes(1);
  });

  it('shelf count tiles link to their lists; Kritik raf stays information only', async () => {
    const { el } = await setup(['Replenishment.Edit'], vi.fn().mockResolvedValue(summary()));
    expect([...el.querySelectorAll('.tile')].map((t) => t.getAttribute('href'))).toEqual([null, '/talepler', '/teslim-al']);
  });
});
