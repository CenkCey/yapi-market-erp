import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { countSummary, diffView, parseCountQuantity } from './count-common';
import { StockCountDetailComponent } from './count-detail';
import { StockCountEntryComponent } from './count-entry';
import { StockCountListComponent } from './count-list';

const problem = (status: number, code: string, detail = 'd', errors?: Record<string, string[]>) =>
  new ApiError(status, { code, status, title: 't', detail, type: 'x', traceId: 'z', ...(errors ? { errors } : {}) } as never);
const unit = (frac = false) => ({ unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: frac });
const variant = (id: number, frac = false) => ({ variantId: id, sku: 'SKU-' + id, isActive: true, unit: unit(frac), productFamily: { productFamilyId: 1, name: 'Çivi ' + id } });
const line = (id: number, counted: string, system: string, over: Record<string, unknown> = {}) => ({
  lineId: id, variantId: 10 + id, sku: 'S' + id, productFamilyName: 'Çivi', unit: unit(), isActive: true, location: 'SHELF_AREA', systemQuantity: system, countedQuantity: counted, reason: 'COUNT', note: null, ...over,
});
const count = (status = 'SUBMITTED', createdBy = 'u1') => ({
  stockCountId: 8001, status, createdAt: '2026-11-10T10:00:00Z', createdBy: { userId: createdBy, displayName: 'Ayşe' }, closedAt: null, closedBy: null,
  lines: [line(1, '12.000', '10.000'), line(2, '3.000', '5.500'), line(3, '4.000', '4.000')],
});
type C = Record<string, (...a: unknown[]) => unknown>;
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

function configure(permissions: string[], api: Record<string, unknown>, userId = 'me', query: Record<string, string> = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      { provide: SessionService, useValue: { currentUser: signal({ userId, permissions }) } },
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query), paramMap: convertToParamMap({ stockCountId: '8001' }) } } },
    ],
  });
}
async function mount<T>(type: new () => T) {
  const fixture = TestBed.createComponent(type);
  await fixture.whenStable();
  fixture.detectChanges();
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  return { fixture, el: fixture.nativeElement as HTMLElement, c: fixture.componentInstance as unknown as C, flush };
}
const press = async (el: Element, label: string, flush: () => Promise<void>) => {
  [...el.querySelectorAll('button')].find((b) => text(b) === label)!.click();
  await flush();
};

describe('count-common', () => {
  it('parses counted quantities (0 valid, empty invalid, unit rules)', () => {
    expect(parseCountQuantity('0', false).value).toBe('0.000');
    expect(parseCountQuantity('2,5', true).value).toBe('2.500');
    expect(parseCountQuantity('', true).error).toBe('Sayılan miktarı yazın.');
    expect(parseCountQuantity('2,5', false).error).toContain('ondalık');
    expect(parseCountQuantity('1,2345', true).error).toContain('3 ondalık');
    expect(parseCountQuantity('-1', true).error).toContain('sıfır');
  });
  it('computes display differences with a true minus', () => {
    expect(diffView('12.000', '10.000')).toEqual({ dir: 'up', text: '+2' });
    expect(diffView('3.000', '5.500')).toEqual({ dir: 'down', text: '−2,5' });
    expect(diffView('4.000', '4.000').dir).toBe('eq');
    expect(countSummary(count().lines)).toEqual({ up: 1, down: 1, eq: 1 });
  });
});

describe('StockCountListComponent', () => {
  const page = (items: unknown[]) => ({ items, totalCount: items.length, page: 1, pageSize: 25 });
  const item = { stockCountId: 8001, status: 'SUBMITTED', lineCount: 3, createdAt: '2026-11-10T10:00:00Z', createdBy: { userId: 'u', displayName: 'Ayşe' }, closedAt: null };

  it('approver opens on Onay bekliyor; others on Tümü; create gated by count permission', async () => {
    const listStockCounts = vi.fn().mockResolvedValue(page([item]));
    configure(['Stock.Read', 'Stock.Adjust.Approve', 'Stock.Count.Shelf'], { listStockCounts });
    const { el } = await mount(StockCountListComponent);
    expect(listStockCounts).toHaveBeenCalledWith(expect.objectContaining({ status: 'SUBMITTED' }));
    expect(el.textContent).toContain('Sayım #8001');
    expect(text(el.querySelector('.head-actions'))).toBe('Yeni sayım');
    expect(el.querySelector('nav.pager')).toBeNull();

    TestBed.resetTestingModule();
    const other = vi.fn().mockResolvedValue(page([item]));
    configure(['Stock.Read'], { listStockCounts: other });
    const r = await mount(StockCountListComponent);
    expect(other).toHaveBeenCalledWith(expect.objectContaining({ status: undefined }));
    expect(r.el.querySelector('.head-actions')).toBeNull();
  });

  it('empty filtered queue explains and offers all counts; deep link filter honoured', async () => {
    const listStockCounts = vi.fn().mockResolvedValue(page([]));
    configure(['Stock.Read', 'Stock.Adjust.Approve'], { listStockCounts });
    const { el, flush } = await mount(StockCountListComponent);
    expect(el.textContent).toContain('Onay bekleyen sayım yok');
    await press(el, 'Tüm sayımları göster', flush);
    expect(listStockCounts).toHaveBeenLastCalledWith(expect.objectContaining({ status: undefined }));
    expect(el.textContent).toContain('Henüz sayım yok');

    TestBed.resetTestingModule();
    const deep = vi.fn().mockResolvedValue(page([item]));
    configure(['Stock.Read'], { listStockCounts: deep }, 'me', { durum: 'APPROVED' });
    await mount(StockCountListComponent);
    expect(deep).toHaveBeenCalledWith(expect.objectContaining({ status: 'APPROVED' }));
  });

  it('forbidden shows the lock state', async () => {
    configure(['Stock.Read'], { listStockCounts: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    const { el } = await mount(StockCountListComponent);
    expect(el.textContent).toContain('Yetkiniz yok');
  });
});

describe('StockCountEntryComponent', () => {
  const set = (c: C, name: string, v: string) => (c[name] as unknown as { set(v: string): void }).set(v);
  const lines = (c: C) => (c['lines'] as unknown as () => { id: string; qtyText: string; location: string; error: string | null }[])();
  const add = async (c: C, t: string) => { set(c, 'variantText', t); await c['addVariant'](); };

  it('without a count permission shows the lock state', async () => {
    configure(['Stock.Read'], {});
    const { el } = await mount(StockCountEntryComponent);
    expect(el.textContent).toContain('Sayım girişi için Raf veya Depo sayım yetkisi gerekir.');
  });

  it('adds blind lines newest first, rejects duplicates per location, allows the other location', async () => {
    const getVariant = vi.fn().mockImplementation((id: number) => Promise.resolve(variant(id)));
    configure(['Stock.Read', 'Stock.Count.Shelf', 'Stock.Count.Warehouse'], { getVariant });
    const { c, el, flush } = await mount(StockCountEntryComponent);
    await add(c, 'abc');
    expect(getVariant).not.toHaveBeenCalled();
    await add(c, '10');
    await add(c, '11');
    expect(lines(c).map((l) => l.id)).toEqual(['11-SHELF_AREA', '10-SHELF_AREA']);
    await add(c, '10');
    expect(getVariant).toHaveBeenCalledTimes(2);
    await flush();
    expect(el.querySelector('#c-variant-err')?.textContent).toContain('zaten listede');
    await press(el, 'Depo', flush);
    await add(c, '10');
    expect(lines(c)).toHaveLength(3);
    expect(el.textContent).not.toContain('Sistem stoğu');
  });

  it('blocks submit until every quantity is filled; 0 is accepted; sends one key per attempt', async () => {
    const createStockCount = vi.fn().mockRejectedValueOnce(problem(503, 'SERVICE_BUSY')).mockResolvedValue({ value: count(), etag: '"e"', location: null });
    configure(['Stock.Read', 'Stock.Count.Shelf'], { getVariant: vi.fn().mockResolvedValue(variant(10)), createStockCount });
    const { c, el, fixture, flush } = await mount(StockCountEntryComponent);
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await add(c, '10');
    await c['submit']();
    await flush();
    expect(createStockCount).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Düzeltilmesi gereken 1 satır var.');
    expect(el.textContent).toContain('Sayılan miktarı yazın.');
    const q = el.querySelector<HTMLInputElement>('#q-10-SHELF_AREA')!;
    q.value = '0';
    q.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(fixture.componentInstance.hasUnsaved()).toBe(true);
    await c['submit']();
    await flush();
    expect(el.querySelector('.alert-error')?.textContent).toContain('Satırlarınız korundu');
    await c['submit']();
    expect(createStockCount).toHaveBeenCalledTimes(2);
    expect(createStockCount.mock.calls[0][0]).toEqual([{ variantId: 10, location: 'SHELF_AREA', countedQuantity: '0.000', reason: 'COUNT' }]);
    expect(createStockCount.mock.calls[1][1]).toBe(createStockCount.mock.calls[0][1]);
    expect(navigate).toHaveBeenCalledWith(['/stok/sayim', 8001], { queryParams: { yeni: 1 } });
    expect(fixture.componentInstance.hasUnsaved()).toBe(false);
  });

  it('OTHER requires a note; note is sent trimmed', async () => {
    const createStockCount = vi.fn().mockResolvedValue({ value: count(), etag: '"e"', location: null });
    configure(['Stock.Count.Warehouse'], { getVariant: vi.fn().mockResolvedValue(variant(10)), createStockCount });
    const { c, el, fixture, flush } = await mount(StockCountEntryComponent);
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await add(c, '10');
    c['onQty']('10-WAREHOUSE', '5');
    c['onReason']('10-WAREHOUSE', 'OTHER');
    await c['submit']();
    await flush();
    expect(el.textContent).toContain('Diğer nedeni için not yazın.');
    expect(createStockCount).not.toHaveBeenCalled();
    c['onNote']('10-WAREHOUSE', '  kırık  ');
    fixture.detectChanges();
    await c['submit']();
    expect(createStockCount.mock.calls[0][0][0]).toMatchObject({ location: 'WAREHOUSE', reason: 'OTHER', note: 'kırık' });
  });

  it('maps COUNT_PENDING, FRACTION_NOT_ALLOWED and 400 line errors', async () => {
    const createStockCount = vi.fn()
      .mockRejectedValueOnce(problem(409, 'COUNT_PENDING', 'Variant 10 has a pending count'))
      .mockRejectedValueOnce(problem(409, 'FRACTION_NOT_ALLOWED', 'variant 10'))
      .mockRejectedValueOnce(problem(400, 'VALIDATION_FAILED', 'd', { 'lines[0].countedQuantity': ['Çok büyük.'] }));
    configure(['Stock.Count.Shelf'], { getVariant: vi.fn().mockResolvedValue(variant(10)), createStockCount });
    const { c, el, flush } = await mount(StockCountEntryComponent);
    await add(c, '10');
    c['onQty']('10-SHELF_AREA', '5');
    await c['submit']();
    await flush();
    expect(el.querySelector('.alert-error')?.textContent).toContain('onay bekleyen bir sayımı var');
    expect(el.querySelector('a[href*="durum=SUBMITTED"]')).not.toBeNull();
    c['onQty']('10-SHELF_AREA', '5');
    await c['submit']();
    await flush();
    expect(el.querySelector('.alert-error')?.textContent).toContain('ondalık miktar girilemez');
    c['onQty']('10-SHELF_AREA', '6');
    await c['submit']();
    await flush();
    expect(el.textContent).toContain('Çok büyük.');
  });
});

describe('StockCountDetailComponent', () => {
  const api = (extra: Record<string, unknown> = {}, c = count()) => ({ getStockCount: vi.fn().mockResolvedValue({ value: c, etag: '"v1"' }), ...extra });

  it('shows differences with word, sign and summary; stock-not-changed banner', async () => {
    configure(['Stock.Read'], api());
    const { el } = await mount(StockCountDetailComponent);
    const rows = [...el.querySelectorAll('tbody tr')].map((r) => text(r.querySelector('.diff')));
    expect(rows).toEqual(['+2 fazla', '−2,5 eksik', '0 fark yok']);
    expect(text(el.querySelector('.count-banner'))).toContain('Stok henüz değişmedi');
    expect(text(el.querySelector('.card-foot'))).toContain('1 fazla');
    expect(el.querySelector('.decision-bar')).toBeNull();
  });

  it('approver (not owner) approves with If-Match and one idempotency key; counter never sees approve', async () => {
    const approveStockCount = vi.fn().mockRejectedValueOnce(problem(503, 'SERVICE_BUSY')).mockResolvedValue({ value: { ...count('APPROVED'), closedAt: '2026-11-10T11:00:00Z', closedBy: { userId: 'me', displayName: 'Mehmet' } }, etag: '"v2"' });
    configure(['Stock.Read', 'Stock.Adjust.Approve'], api({ approveStockCount }));
    const { el, flush } = await mount(StockCountDetailComponent);
    expect(text(el.querySelector('.decision-info'))).toContain('2 satırda stok değişecek');
    await press(el, 'Onayla', flush);
    expect(text(el.querySelector('.modal h2'))).toBe('Sayım #8001 onaylansın mı?');
    await press(el.querySelector('.modal')!, 'Onayla', flush);
    expect(el.querySelector('.modal .alert-error')?.textContent).toContain('Sistem meşgul');
    await press(el.querySelector('.modal')!, 'Onayla', flush);
    expect(approveStockCount).toHaveBeenCalledWith(8001, '"v1"', expect.any(String));
    expect(approveStockCount.mock.calls[1][2]).toBe(approveStockCount.mock.calls[0][2]);
    expect(el.querySelector('.decision-bar')).toBeNull();
    expect(text(el.querySelector('.count-banner'))).toContain('Fark stoğa işlendi');

    TestBed.resetTestingModule();
    configure(['Stock.Read', 'Stock.Adjust.Approve'], api({}, count('SUBMITTED', 'me')));
    const own = await mount(StockCountDetailComponent);
    expect(text(own.el.querySelector('.decision-bar'))).toContain('dört göz kuralı');
    expect([...own.el.querySelectorAll('.decision-bar button')].map((b) => text(b))).toEqual(['Sayımı iptal et']);
  });

  it('INSUFFICIENT_STOCK keeps the count pending with a persistent alert', async () => {
    const approveStockCount = vi.fn().mockRejectedValue(problem(409, 'INSUFFICIENT_STOCK', 'The shelf stock of variant 11 is lower'));
    configure(['Stock.Read', 'Stock.Adjust.Approve'], api({ approveStockCount }));
    const { el, flush } = await mount(StockCountDetailComponent);
    await press(el, 'Onayla', flush);
    await press(el.querySelector('.modal')!, 'Onayla', flush);
    expect(el.querySelector('.modal')).toBeNull();
    expect(text(el.querySelector('.alert-error'))).toContain('hiçbir stok değişmedi');
    expect(el.querySelector('.decision-bar')).not.toBeNull();
  });

  it('STALE_VERSION reloads with a warning; INVALID_STATE_TRANSITION reloads with info; FOUR_EYES hides approve', async () => {
    const reject = vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockRejectedValueOnce(problem(409, 'INVALID_STATE_TRANSITION')).mockRejectedValue(problem(403, 'FOUR_EYES_REQUIRED'));
    const getStockCount = vi.fn().mockResolvedValueOnce({ value: count(), etag: '"v1"' }).mockResolvedValueOnce({ value: count(), etag: '"v2"' }).mockResolvedValue({ value: count('APPROVED'), etag: '"v3"' });
    configure(['Stock.Read', 'Stock.Adjust.Approve'], { getStockCount, rejectStockCount: reject });
    const { el, flush } = await mount(StockCountDetailComponent);
    await press(el, 'Reddet', flush);
    await press(el.querySelector('.modal')!, 'Reddet', flush);
    expect(text(el.querySelector('.alert-warn'))).toContain('Güncel hali yüklendi');
    expect(getStockCount).toHaveBeenCalledTimes(2);
    await press(el, 'Reddet', flush);
    await press(el.querySelector('.modal')!, 'Reddet', flush);
    expect(text(el.querySelector('.alert-info:not(.count-banner)'))).toContain('zaten sonuçlanmış');
    expect(el.querySelector('.decision-bar')).toBeNull();

    TestBed.resetTestingModule();
    configure(['Stock.Read', 'Stock.Adjust.Approve'], { getStockCount: vi.fn().mockResolvedValue({ value: count(), etag: '"v1"' }), rejectStockCount: vi.fn().mockRejectedValue(problem(403, 'FOUR_EYES_REQUIRED')) });
    const f = await mount(StockCountDetailComponent);
    await press(f.el, 'Reddet', f.flush);
    await press(f.el.querySelector('.modal')!, 'Reddet', f.flush);
    expect(text(f.el.querySelector('.alert-warn'))).toContain('dört göz kuralı');
    expect(f.el.querySelector('.decision-bar')).toBeNull();
  });

  it('counter cancels own submitted count with If-Match', async () => {
    const cancelStockCount = vi.fn().mockResolvedValue({ value: { ...count('CANCELLED', 'me'), closedAt: '2026-11-10T11:00:00Z', closedBy: { userId: 'me', displayName: 'Ayşe' } }, etag: '"v2"' });
    configure(['Stock.Read', 'Stock.Count.Shelf'], api({ cancelStockCount }, count('SUBMITTED', 'me')));
    const { el, flush } = await mount(StockCountDetailComponent);
    await press(el, 'Sayımı iptal et', flush);
    await press(el.querySelector('.modal')!, 'Sayımı iptal et', flush);
    expect(cancelStockCount).toHaveBeenCalledWith(8001, '"v1"');
    expect(el.querySelector('app-count-status')?.textContent).toContain('İptal edildi');
  });

  it('not found shows a message with a way back', async () => {
    configure(['Stock.Read'], { getStockCount: vi.fn().mockRejectedValue(problem(404, 'NOT_FOUND')) });
    const { el } = await mount(StockCountDetailComponent);
    expect(el.textContent).toContain('Sayım bulunamadı.');
    expect(el.textContent).toContain('Sayımlara dön');
  });
});
