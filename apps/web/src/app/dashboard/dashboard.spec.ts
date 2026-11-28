import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { addDays, dayDiff, formatDateOnly, storeToday } from '../core/format';
import { PoDetailComponent } from '../procurement/po-detail';
import { PoListComponent } from '../procurement/po-list';
import { shipmentDateError, shipmentTiming } from '../procurement/po-common';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { buildCards, DashboardComponent, urgentRow } from './dashboard';

const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const summary = (o: Record<string, unknown> = {}) => ({ storeDate: '2026-11-17', criticalShelfSkus: 3, criticalWarehouseSkus: 0, openReplenishmentRequests: 2, pendingProcurementRequests: 4, openPurchaseOrders: 7, expectedReceipts: 2, todaySalesCount: 12, todaySalesTotal: '1245.50', urgent: { items: [], totalCount: 0 }, recentMovements: [], ...o });

async function setupDash(getDashboardSummary: ReturnType<typeof vi.fn>, permissions = ['Stock.Read']) {
  TestBed.configureTestingModule({
    providers: [provideRouter([]), { provide: ApiClient, useValue: { getDashboardSummary } }, { provide: SessionService, useValue: { currentUser: signal({ permissions }) } }],
  });
  const fixture = TestBed.createComponent(DashboardComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  return { el: fixture.nativeElement as HTMLElement, flush };
}

describe('date-only helpers', () => {
  it('parses without timezone shifts and rejects impossible dates', () => {
    expect(dayDiff('2026-12-03', '2026-12-04')).toBe(1);
    expect(dayDiff('2026-02-31', '2026-03-01')).toBeNull();
    expect(addDays('2026-12-31', 1)).toBe('2027-01-01');
    expect(formatDateOnly('2026-12-03')).toContain('3 Ara 2026');
    expect(storeToday(new Date('2026-11-17T21:30:00Z'))).toBe('2026-11-18'); // Istanbul is UTC+3: already the next day
  });
  it('shipment timing: late and today only for open orders; date window precheck', () => {
    expect(shipmentTiming('SUBMITTED', '2026-11-15', '2026-11-17')).toEqual({ kind: 'late', days: 2 });
    expect(shipmentTiming('SUBMITTED', '2026-11-17', '2026-11-17').kind).toBe('today');
    expect(shipmentTiming('COMPLETED', '2026-11-01', '2026-11-17').kind).toBe('none');
    expect(shipmentTiming('SUBMITTED', null, '2026-11-17').kind).toBe('none');
    expect(shipmentDateError('2026-02-31', '2026-11-17')).not.toBeNull();
    expect(shipmentDateError('2029-01-01', '2026-11-17')).not.toBeNull();
    expect(shipmentDateError('', '2026-11-17')).toBeNull();
  });
});

describe('dashboard cards', () => {
  it('role puts own work first; money string stays a string', () => {
    const keys = (p: string[]) => buildCards(summary() as never, p).map((c) => c.key);
    expect(keys(['Stock.Read'])).toEqual(['shelf', 'wh', 'repl', 'proc', 'recv', 'sales']);
    expect(keys(['Stock.Read', 'Procurement.Approve'])[0]).toBe('proc');
    expect(keys(['Replenishment.Fulfil', 'GoodsReceipt.Confirm']).slice(0, 2)).toEqual(['repl', 'recv']);
    expect(buildCards(summary({ todaySalesTotal: '1245.50' }) as never, []).find((c) => c.key === 'sales')!.sub).toBe('1.245,50 ₺');
  });
  it('nav: Panel first, needs Stock.Read', () => {
    expect(visibleNavGroups(NAV_GROUPS, ['Stock.Read'], () => true)[0].items[0].path).toBe('/panel');
    expect(visibleNavGroups(NAV_GROUPS, [], () => true).some((g) => g.items.some((i) => i.path === '/panel'))).toBe(false);
  });
});

describe('DashboardComponent', () => {
  it('renders six linked cards from one call with filter params', async () => {
    const get = vi.fn().mockResolvedValue(summary());
    const { el } = await setupDash(get);
    expect(get).toHaveBeenCalledTimes(1);
    const cards = Array.from(el.querySelectorAll<HTMLAnchorElement>('a.kpi-card'));
    expect(cards.length).toBe(6);
    const href = (k: string) => cards.find((c) => text(c).includes(k))!.getAttribute('href')!;
    expect(href('Açık iç ikmal')).toContain('/stok/ikmal?durum=CREATED&durum=PREPARING&durum=ON_HOLD&durum=PARTIALLY_SHIPPED&durum=SHIPPED');
    expect(href('Beklenen mal kabul')).toBe('/tedarik/siparisler?durum=acik');
    expect(text(cards.find((c) => text(c).includes('Beklenen'))!)).toContain('7 açık siparişin 2 tanesi yolda');
    expect(text(cards.find((c) => text(c).includes('Bugünkü'))!)).toContain('1.245,50 ₺');
    expect(text(cards.find((c) => text(c).includes('Kritik depo'))!)).toContain('Sakin');
    expect(text(cards.find((c) => text(c).includes('Kritik raf'))!)).toContain('Dikkat');
  });
  it('error: alert plus retry, no placeholder cards; 403: lock state, no refresh', async () => {
    const get = vi.fn().mockRejectedValueOnce(new NetworkError('x')).mockResolvedValue(summary());
    const { el, flush } = await setupDash(get);
    expect(text(el.querySelector('[role=alert]'))).toContain('Panel özeti yüklenemedi');
    expect(el.querySelector('.kpi-card')).toBeNull();
    Array.from(el.querySelectorAll('button')).find((b) => text(b) === 'Tekrar dene')!.click();
    await flush();
    expect(el.querySelectorAll('a.kpi-card').length).toBe(6);
    TestBed.resetTestingModule();
    const f = await setupDash(vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')));
    expect(text(f.el)).toContain('Panel için yetkiniz yok');
    expect(f.el.querySelector('button')).toBeNull();
  });
  it('failed refresh keeps old numbers and says so', async () => {
    const get = vi.fn().mockResolvedValueOnce(summary()).mockRejectedValue(new NetworkError('x'));
    const { el, flush } = await setupDash(get);
    el.querySelector<HTMLButtonElement>('.head-actions button')!.click();
    await flush();
    expect(el.querySelectorAll('a.kpi-card').length).toBe(6);
    expect(text(el.querySelector('.head-actions'))).toContain('yenilenemedi');
  });
});

const listItem = (o: Record<string, unknown>) => ({ purchaseOrderId: 501, supplier: { supplierId: 5, code: 'T5', name: 'Firma', isActive: true }, status: 'SUBMITTED', lineCount: 1, createdAt: '2026-11-17T10:00:00Z', createdBy: { userId: 1, displayName: 'M' }, closedAt: null, etag: '"o"', shipmentStatus: 'IN_TRANSIT', expectedDeliveryDate: null, ...o });

describe('PO list shipment column', () => {
  it('open row shows status; closed row shows a dash', async () => {
    const items = [listItem({}), listItem({ purchaseOrderId: 502, status: 'COMPLETED' })];
    TestBed.configureTestingModule({
      providers: [provideRouter([]),
        { provide: ApiClient, useValue: { listPurchaseOrders: vi.fn().mockResolvedValue({ items, totalCount: 2, page: 1, pageSize: 25 }), listSuppliers: vi.fn().mockResolvedValue({ items: [] }) } },
        { provide: ActivatedRoute, useValue: { queryParamMap: new BehaviorSubject(convertToParamMap({ durum: 'tumu' })), snapshot: {} } }],
    });
    const fx = TestBed.createComponent(PoListComponent);
    await fx.whenStable(); fx.detectChanges();
    const rows = fx.nativeElement.querySelectorAll('tbody tr');
    expect(text(rows[0].querySelector('[data-l=Sevkiyat]'))).toContain('Yolda');
    expect(text(rows[1].querySelector('[data-l=Sevkiyat]'))).toBe('—');
  });
});

const sup = { supplierId: 5, code: 'T5', name: 'Firma', isActive: true };
const po = (o: Record<string, unknown> = {}) => ({ purchaseOrderId: 501, supplier: sup, status: 'SUBMITTED', lines: [], createdAt: '2026-11-17T12:00:00Z', createdBy: { userId: 1, displayName: 'M' }, closedAt: null, closedBy: null, closeReason: null, etag: '"o1"', shipmentStatus: 'AWAITING_SHIPMENT', expectedDeliveryDate: null, ...o });

async function setupPo(permissions: string[], api: Record<string, unknown> = {}, initial = po()) {
  TestBed.configureTestingModule({
    providers: [provideRouter([]),
      { provide: ApiClient, useValue: { getPurchaseOrder: vi.fn().mockResolvedValue({ value: initial, etag: '"o1"' }), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { paramMap: new BehaviorSubject(convertToParamMap({ id: '501' })), snapshot: { paramMap: convertToParamMap({ id: '501' }) } } }],
  });
  const fx = TestBed.createComponent(PoDetailComponent);
  await fx.whenStable(); fx.detectChanges();
  const el = fx.nativeElement as HTMLElement;
  const flush = async () => { await fx.whenStable(); fx.detectChanges(); };
  const btn = (label: string) => Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label)!;
  const pick = async (v: string) => { const r = el.querySelector<HTMLInputElement>(`input[name=ship-status][value=${v}]`)!; r.checked = true; r.dispatchEvent(new Event('change')); await flush(); };
  const date = async (v: string) => { const i = el.querySelector<HTMLInputElement>('#ship-date')!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
  const submit = async () => { el.querySelector('.ship-form')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
  return { el, flush, btn, pick, date, submit };
}

describe('PO shipment strip', () => {
  it('edit control only for Procurement.Approve on an open order; closed shows caption', async () => {
    expect((await setupPo(['Stock.Read', 'Procurement.Approve'])).el.querySelector('#ship-edit-btn')).not.toBeNull();
    TestBed.resetTestingModule();
    expect((await setupPo(['Stock.Read'])).el.querySelector('#ship-edit-btn')).toBeNull();
    TestBed.resetTestingModule();
    const c = await setupPo(['Procurement.Approve'], {}, po({ status: 'CLOSED_SHORT', shipmentStatus: 'IN_TRANSIT', expectedDeliveryDate: '2026-12-03' }) as never);
    expect(c.el.querySelector('#ship-edit-btn')).toBeNull();
    expect(text(c.el.querySelector('.ship-card'))).toContain('Sipariş kapandığı için değiştirilemez.');
    expect(text(c.el.querySelector('.ship-card'))).toContain('3 Ara 2026');
  });
  it('saves with the etag, null date, then replaces the model and etag', async () => {
    const set = vi.fn().mockResolvedValue({ value: po({ shipmentStatus: 'IN_TRANSIT' }), etag: '"o2"' });
    const t = await setupPo(['Procurement.Approve'], { setPurchaseOrderShipment: set });
    t.btn('Sevkiyatı düzenle').click(); await t.flush();
    await t.pick('IN_TRANSIT'); await t.submit();
    expect(set).toHaveBeenCalledWith(501, 'IN_TRANSIT', null, '"o1"');
    expect(text(t.el.querySelector('.ship-card'))).toContain('Sevkiyat bilgisi kaydedildi.');
    expect(t.el.querySelector('.ship-form')).toBeNull();
  });
  it('untouched save skips the request; bad date sends nothing', async () => {
    const set = vi.fn();
    const t = await setupPo(['Procurement.Approve'], { setPurchaseOrderShipment: set });
    t.btn('Sevkiyatı düzenle').click(); await t.flush();
    await t.submit();
    expect(set).not.toHaveBeenCalled();
    t.btn('Sevkiyatı düzenle').click(); await t.flush();
    await t.date('2040-01-01'); await t.submit();
    expect(set).not.toHaveBeenCalled();
    expect(text(t.el.querySelector('#ship-date-err'))).toContain('en fazla bir yıl');
  });
  it('STALE_VERSION keeps typed values and reloads on request; late badge shown', async () => {
    const set = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const t = await setupPo(['Procurement.Approve'], { setPurchaseOrderShipment: set }, po({ expectedDeliveryDate: addDays(storeToday(), -3) }) as never);
    expect(text(t.el.querySelector('.ship-facts'))).toContain('Gecikti');
    t.btn('Sevkiyatı düzenle').click(); await t.flush();
    await t.pick('IN_TRANSIT'); await t.submit();
    expect(text(t.el.querySelector('.ship-form [role=alert]'))).toContain('Sevkiyat bilgisi kaydedilmedi.');
    t.btn('Güncel hali yükle').click(); await t.flush();
    expect(t.el.querySelector<HTMLInputElement>('input[name=ship-status][value=IN_TRANSIT]')!.checked).toBe(true);
  });
  it('INVALID_STATE_TRANSITION closes the form after reload', async () => {
    const set = vi.fn().mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION'));
    const t = await setupPo(['Procurement.Approve'], { setPurchaseOrderShipment: set });
    t.btn('Sevkiyatı düzenle').click(); await t.flush();
    await t.pick('IN_TRANSIT'); await t.submit();
    expect(text(t.el.querySelector('.ship-form [role=alert]'))).toContain('artık açık değil');
    t.btn('Güncel hali yükle').click(); await t.flush();
    expect(t.el.querySelector('.ship-form')).toBeNull();
  });
});

describe('W02 urgent actions and recent movements', () => {
  const now = new Date('2026-11-19T12:00:00Z');
  const item = (kind: string, targetId = 5, over: Record<string, unknown> = {}) => ({ kind, targetId, variantId: null, sku: null, label: null, since: '2026-11-17T12:00:00Z', ...over }) as never;
  it('maps kinds to Turkish titles and existing routes, shows label/sku and age', () => {
    expect(urgentRow(item('RECEIPT_OVERDUE', 3), now)).toMatchObject({ title: 'Sipariş #3 gecikti', link: ['/tedarik/siparisler', '3'], sub: '2 gün önce' });
    expect(urgentRow(item('STOCK_COUNT_APPROVAL', 4), now).link).toEqual(['/stok/sayim', '4']);
    expect(urgentRow(item('REPLENISHMENT_TO_PREPARE', 9, { label: 'Çimento', sku: 'C-1' }), now)).toMatchObject({ link: ['/stok/ikmal', '9'], sub: 'Çimento · C-1 · 2 gün önce' });
    expect(urgentRow(item('PROCUREMENT_APPROVAL', 2), now).link).toEqual(['/tedarik/talepler', '2']);
    expect(urgentRow(item('REPLENISHMENT_DISCREPANCY', 1), now)).toMatchObject({ link: ['/stok/teslimler'], query: { durum: 'fark' } });
    expect(urgentRow(item('SOMETHING_NEW', 1), now).link).toBeNull();
  });
  it('critical cards link to the stock page with belowMinimum', () => {
    const cards = buildCards(summary() as never, []);
    expect(cards.find((c) => c.key === 'shelf')!.query).toEqual({ belowMinimum: 'shelf' });
    expect(cards.find((c) => c.key === 'wh')!.query).toEqual({ belowMinimum: 'warehouse' });
  });
  it('renders rows, the "N daha" hint, movements and the empty state', async () => {
    const mv = { movementId: 1, movementType: 'SALE', variantId: 10001, sku: 'S-1', productFamilyName: 'Çimento', unit: { name: 'Çuval' }, quantity: '3.000', occurredAt: new Date().toISOString() };
    const { el } = await setupDash(vi.fn().mockResolvedValue(summary({ urgent: { items: [item('RECEIPT_EXPECTED', 8, { since: new Date().toISOString() })], totalCount: 4 }, recentMovements: [mv] })));
    expect(text(el)).toContain('Sipariş #8: teslim bekleniyor');
    expect(text(el)).toContain('3 daha');
    expect(text(el)).toContain('Satış · 3 Çuval');
    expect(el.querySelector<HTMLAnchorElement>('a.dash-all')?.getAttribute('href')).toBe('/stok/hareketler');
    TestBed.resetTestingModule();
    const empty = await setupDash(vi.fn().mockResolvedValue(summary()));
    expect(text(empty.el)).toContain('Acil iş yok. Her şey yolunda.');
    expect(text(empty.el)).toContain('Henüz stok hareketi yok.');
  });
});
