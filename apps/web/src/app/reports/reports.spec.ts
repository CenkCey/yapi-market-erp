import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { of } from 'rxjs';
import { routes } from '../app.routes';
import { SessionService } from '../core/session.service';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { ReportsComponent } from './reports';
import { percent, apiRange, autoGranularity, isCanonicalReport, niceAxis, parseReportQuery, presetOf, presetRange, rangeError, sumMoney, toReportParams } from './report-query';
import { storeToday } from '../core/format';

const TODAY = storeToday();
const q = (o: Record<string, string>) => convertToParamMap(o);
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const totals = { completedCount: 3, completedLineCount: 5, completedTotal: '1250.00', cancelledCount: 1, cancelledTotal: '40.00', cancelRate: 0.25 };
const summary = (extra = {}) => ({
  from: '2026-10-29', to: '2026-11-28', granularity: 'day', totals,
  buckets: [
    { bucketStart: '2026-11-26', completedCount: 3, completedLineCount: 5, completedTotal: '1250.00', cancelledCount: 1, cancelledTotal: '40.00' },
    { bucketStart: '2026-11-27', completedCount: 0, completedLineCount: 0, completedTotal: '0.00', cancelledCount: 0, cancelledTotal: '0.00' },
  ], ...extra,
});

describe('report query', () => {
  it('presets are inclusive store dates and round-trip through presetOf', () => {
    const t = '2026-11-27';
    expect(presetRange('30', t)).toEqual({ from: '2026-10-29', to: t });
    expect(presetRange('today', t)).toEqual({ from: t, to: t });
    expect(presetRange('lastMonth', t)).toEqual({ from: '2026-10-01', to: '2026-10-31' });
    expect(presetRange('month', t)).toEqual({ from: '2026-11-01', to: t });
    expect(presetOf({ from: '2026-11-01', to: '2026-11-02' }, t)).toBe('custom');
    expect(presetOf(presetRange('90', t), t)).toBe('90');
  });
  it('sends the exclusive end (inclusive + 1 day)', () => {
    expect(apiRange({ from: '2026-11-01', to: '2026-11-30' })).toEqual({ from: '2026-11-01', to: '2026-12-01' });
  });
  it('validates range locally', () => {
    expect(rangeError('2026-11-02', '2026-11-01')).toBe('Bitiş tarihi başlangıçtan önce olamaz.');
    expect(rangeError('2026-01-01', '2027-01-02')).toBe('En fazla 366 günlük aralık seçilebilir.');
    expect(rangeError('2026-01-01', '2026-12-31')).toBeNull();
    expect(rangeError('x', '2026-01-01')).not.toBeNull();
  });
  it('auto granularity by length', () => {
    expect(autoGranularity({ from: '2026-11-01', to: '2026-11-30' })).toBe('day');
    expect(autoGranularity({ from: '2026-09-01', to: '2026-10-31' })).toBe('week');
    expect(autoGranularity({ from: '2026-01-01', to: '2026-10-31' })).toBe('month');
  });
  it('junk URL falls back to defaults and defaults are canonical', () => {
    const s = parseReportQuery(q({ from: '2026-13-01', to: 'x', g: 'year', gorunum: 'zzz', limit: '7' }), TODAY);
    expect(s).toMatchObject({ view: 'ozet', range: presetRange('30', TODAY), granularity: null, limit: 20 });
    expect(isCanonicalReport(q({}), s, TODAY)).toBe(true);
    expect(isCanonicalReport(q({ g: 'year' }), s, TODAY)).toBe(false);
  });
  it('custom state round-trips', () => {
    const s = parseReportQuery(q({ gorunum: 'urunler', from: '2026-11-01', to: '2026-11-10', sirala: 'ciro', kategori: '4', limit: '50' }), TODAY);
    expect(s).toMatchObject({ view: 'urunler', sort: '-revenue', categoryId: 4, limit: 50 });
    expect(toReportParams(s, TODAY)).toMatchObject({ gorunum: 'urunler', from: '2026-11-01', to: '2026-11-10', sirala: 'ciro', kategori: 4, limit: 50, g: null });
  });
  it('sums money in cents without floats', () => {
    expect(sumMoney(['0.10', '0.20', '1250'])).toBe('1250.30');
    expect(sumMoney([])).toBe('0.00');
  });
  it('percent shows a floor for tiny non-zero shares', () => {
    expect(percent(0.0004)).toBe('<%0,1');
    expect(percent(0)).toBe('%0,0');
    expect(percent(0.032)).toBe('%3,2');
  });
  it('nice axis tops cover the max', () => {
    for (const m of [0, 1, 7, 1250, 99999]) expect(niceAxis(m).top).toBeGreaterThanOrEqual(m);
  });
});

async function setup(api: Record<string, unknown>, opts: { permissions?: string[]; query?: Record<string, string> } = {}) {
  TestBed.configureTestingModule({
    imports: [ReportsComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listCategories: vi.fn().mockResolvedValue({ items: [{ categoryId: 4, name: 'Boya' }] }), listBrands: vi.fn().mockResolvedValue({ items: [] }), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ userId: 'm', userName: 'm', permissions: opts.permissions ?? ['Reports.View'] }) } },
      { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(opts.query ?? {})) } },
    ],
  });
  const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(ReportsComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  return { fixture, el, nav, flush };
}

describe('ReportsComponent', () => {
  afterEach(() => vi.useRealTimers());

  it('without Reports.View shows the notice and sends no request', async () => {
    const get = vi.fn();
    const t = await setup({ getSalesSummaryReport: get }, { permissions: ['Stock.Read'] });
    expect(text(t.el)).toContain('Raporlar için yetkiniz yok.');
    expect(get).not.toHaveBeenCalled();
  });

  it('R1 loads the default range, shows KPIs, chart columns and the table', async () => {
    const get = vi.fn().mockResolvedValue(summary());
    const t = await setup({ getSalesSummaryReport: get });
    const r = presetRange('30', TODAY);
    expect(get).toHaveBeenCalledWith({ from: r.from, to: apiRange(r).to, granularity: 'day' });
    expect(text(t.el)).toContain('1.250,00 ₺');
    expect(text(t.el)).toContain('%25,0');
    expect(t.el.querySelectorAll('g.col').length).toBe(2);
    expect(t.el.querySelectorAll('tbody tr').length).toBe(2);
    expect(text(t.el.querySelector('tbody tr:last-child'))).toContain('—');
  });

  it('R1 empty range shows the empty state', async () => {
    const empty = { ...totals, completedCount: 0, completedLineCount: 0, completedTotal: '0.00', cancelledCount: 0, cancelledTotal: '0.00', cancelRate: 0 };
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary({ totals: empty })) });
    expect(text(t.el)).toContain('Bu aralıkta tamamlanmış satış yok.');
  });

  it('shows an error with retry', async () => {
    const get = vi.fn().mockRejectedValueOnce(new Error('x')).mockResolvedValue(summary());
    const t = await setup({ getSalesSummaryReport: get });
    expect(text(t.el)).toContain('Rapor yüklenemedi.');
    (Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Tekrar dene') as HTMLButtonElement).click();
    await t.flush();
    expect(t.el.querySelectorAll('g.col').length).toBe(2);
  });

  it('invalid custom range shows an error without navigating; a valid range commits after 300 ms', async () => {
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary()) });
    const c = t.fixture.componentInstance as unknown as { onDate(w: 'from' | 'to', v: string): void };
    vi.useFakeTimers();
    t.nav.mockClear();
    c.onDate('from', '2026-11-20');
    c.onDate('to', '2026-11-10');
    vi.advanceTimersByTime(299);
    expect(t.nav).not.toHaveBeenCalled();
    vi.advanceTimersByTime(2);
    t.fixture.detectChanges();
    expect(text(t.el)).toContain('Bitiş tarihi başlangıçtan önce olamaz.');
    expect(t.nav).not.toHaveBeenCalled();
    c.onDate('to', '2026-11-25');
    vi.advanceTimersByTime(301);
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ from: '2026-11-20', to: '2026-11-25' }) }));
  });

  it('R2 renders rows, the money sum, the sort header and passes filters', async () => {
    const unit = { unitId: 1, code: 'adet', name: 'Adet', allowsFractionalQuantity: false };
    const get = vi.fn().mockResolvedValue({ from: 'a', to: 'b', sort: '-revenue', items: [
      { variantId: 7, sku: 'BYA-1', productFamilyName: 'Boya', unit, isActive: false, quantity: '8.000', revenue: '100.10', saleCount: 2 },
      { variantId: 8, sku: 'BYA-2', productFamilyName: 'Fırça', unit, isActive: true, quantity: '2.500', revenue: '0.20', saleCount: 1 },
    ] });
    const t = await setup({ getTopVariantsReport: get }, { query: { gorunum: 'urunler', sirala: 'ciro', kategori: '4' } });
    expect(get).toHaveBeenCalledWith(expect.objectContaining({ sort: '-revenue', categoryId: 4, limit: 20 }));
    expect(text(t.el)).toContain('Pasif');
    expect(text(t.el)).toContain('2,5 Adet');
    expect(text(t.el.querySelector('tfoot'))).toContain('100,30 ₺');
    expect(t.el.querySelector('th[aria-sort="descending"]')?.textContent).toContain('Ciro');
  });

  it('R3 labels the null brand and links the drill-down only with an id', async () => {
    const get = vi.fn().mockResolvedValue({ from: 'a', to: 'b', dimension: 'brand', items: [
      { id: null, name: null, revenue: '75.00', saleCount: 1, lineCount: 1 }, { id: 3, name: 'Bosch', revenue: '25.00', saleCount: 1, lineCount: 1 },
    ] });
    const t = await setup({ getSalesByGroupReport: get }, { query: { gorunum: 'grup', grup: 'marka' } });
    expect(get).toHaveBeenCalledWith(expect.objectContaining({ dimension: 'brand' }));
    expect(text(t.el)).toContain('Markasız ürünler');
    expect(text(t.el)).toContain('%75,0');
    expect(t.el.querySelectorAll('tbody a').length).toBe(1);
  });
});

describe('reports routing and nav', () => {
  it('route is guarded and nav needs Reports.View', () => {
    expect(routes.find((r) => r.path === 'raporlar')?.canActivate?.length).toBe(1);
    const entries = (perms: string[]) => visibleNavGroups(NAV_GROUPS, perms, (p) => p === '/raporlar').flatMap((g) => g.items.map((i) => i.path));
    expect(entries(['Reports.View'])).toEqual(['/raporlar']);
    expect(entries(['Stock.Read'])).toEqual([]);
  });
});

describe('ReportsComponent details', () => {
  const problem = (status: number, code: string) => new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', errors: {} } as never);
  const btn = (el: HTMLElement, label: string) => Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label || text(b).endsWith(' ' + label));

  it('chart: arrows move the roving tab stop and open the tooltip; Escape closes it', async () => {
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary()) });
    const cols = () => Array.from(t.el.querySelectorAll('g.col'));
    expect(cols().map((c) => c.getAttribute('tabindex'))).toEqual(['0', '-1']);
    const svg = t.el.querySelector('svg.rp-svg') as SVGElement;
    svg.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    await t.flush();
    expect(cols().map((c) => c.getAttribute('tabindex'))).toEqual(['-1', '0']);
    expect(text(t.el.querySelector('[role=tooltip]'))).toContain('Ciro');
    svg.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await t.flush();
    expect(t.el.querySelector('[role=tooltip]')).toBeNull();
  });

  it('table toggles open and closed', async () => {
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary()) });
    btn(t.el, 'Tabloyu gizle')!.click();
    await t.flush();
    expect(t.el.querySelector('table')).toBeNull();
    btn(t.el, 'Tabloyu göster')!.click();
    await t.flush();
    expect(t.el.querySelector('table')).not.toBeNull();
  });

  it('cancelled marker and legend entries appear only when relevant', async () => {
    const bucket = (start: string, cancelled: number) => ({ bucketStart: start, completedCount: 1, completedLineCount: 1, completedTotal: '10.00', cancelledCount: cancelled, cancelledTotal: '5.00' });
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary({ buckets: [bucket('2026-11-01', 1), bucket(TODAY, 0)] })) });
    expect(t.el.querySelectorAll('.rp-cancel').length).toBe(1);
    expect(text(t.el.querySelector('.rp-legend'))).toContain('İptal edilen satış');
    expect(text(t.el.querySelector('.rp-legend'))).toContain('Devam eden dönem');
  });

  it('no cancelled marker or legend without cancellations', async () => {
    const b = { bucketStart: '2026-11-01', completedCount: 1, completedLineCount: 1, completedTotal: '10.00', cancelledCount: 0, cancelledTotal: '0.00' };
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary({ buckets: [b] })) });
    expect(t.el.querySelectorAll('.rp-cancel').length).toBe(0);
    expect(text(t.el.querySelector('.rp-legend'))).not.toContain('İptal edilen satış');
  });

  it('week granularity comes from the URL and the Ay radio sets month', async () => {
    const get = vi.fn().mockResolvedValue(summary({ granularity: 'week' }));
    const t = await setup({ getSalesSummaryReport: get }, { query: { g: 'week' } });
    expect(get).toHaveBeenCalledWith(expect.objectContaining({ granularity: 'week' }));
    btn(t.el, 'Ay')!.click();
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ g: 'month' }) }));
  });

  it('request uses the exclusive end (user end + 1 day)', async () => {
    const get = vi.fn().mockResolvedValue(summary());
    await setup({ getSalesSummaryReport: get }, { query: { from: '2026-11-01', to: '2026-11-30' } });
    expect(get).toHaveBeenCalledWith({ from: '2026-11-01', to: '2026-12-01', granularity: 'day' });
  });

  it('403 shows the permission message without retry', async () => {
    const t = await setup({ getSalesSummaryReport: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    expect(text(t.el)).toContain('Raporları görme yetkiniz yok.');
    expect(btn(t.el, 'Tekrar dene')).toBeUndefined();
  });

  it('drill link carries the period and the group id', async () => {
    const get = vi.fn().mockResolvedValue({ from: 'a', to: 'b', dimension: 'category', items: [{ id: 4, name: 'Boya', revenue: '1.00', saleCount: 1, lineCount: 1 }] });
    const t = await setup({ getSalesByGroupReport: get }, { query: { gorunum: 'grup', from: '2026-11-01', to: '2026-11-10' } });
    const c = t.fixture.componentInstance as unknown as { drillParams(i: unknown): Record<string, unknown> };
    expect(c.drillParams({ id: 4, name: 'Boya' })).toMatchObject({ gorunum: 'urunler', from: '2026-11-01', to: '2026-11-10', kategori: 4, marka: null });
  });

  it('a stale response never overwrites a newer one', async () => {
    let first!: (v: unknown) => void, second!: (v: unknown) => void;
    const get = vi.fn()
      .mockImplementationOnce(() => new Promise((r) => { first = r; }))
      .mockImplementationOnce(() => new Promise((r) => { second = r; }));
    const t = await setup({ getSalesSummaryReport: get });
    const c = t.fixture.componentInstance as unknown as { load(): Promise<void> };
    const p2 = c.load();
    second(summary({ totals: { ...totals, completedTotal: '2.00' } }));
    await p2;
    first(summary({ totals: { ...totals, completedTotal: '1.00' } }));
    await t.flush();
    expect(text(t.el.querySelector('.kpi-num'))).toBe('2,00 ₺');
  });

  it('a user arriving after the first load triggers the request', async () => {
    const get = vi.fn().mockResolvedValue(summary());
    const user = signal<{ userId: string; userName: string; permissions: string[] } | null>(null);
    TestBed.configureTestingModule({
      imports: [ReportsComponent],
      providers: [provideRouter([]), { provide: ApiClient, useValue: { getSalesSummaryReport: get } }, { provide: SessionService, useValue: { currentUser: user } },
        { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap({})) } }],
    });
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(ReportsComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    expect(get).not.toHaveBeenCalled();
    user.set({ userId: 'm', userName: 'm', permissions: ['Reports.View'] });
    for (let i = 0; i < 3; i++) { await fixture.whenStable(); fixture.detectChanges(); }
    expect(get).toHaveBeenCalledTimes(1);
    expect(fixture.nativeElement.querySelectorAll('g.col').length).toBe(2);
  });

  it('preset radios: roving tabindex and arrow keys select the neighbour', async () => {
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue(summary()) });
    const radios = Array.from(t.el.querySelectorAll<HTMLButtonElement>('.rp-bar [role=radio]')).slice(0, 7);
    expect(radios.filter((r) => r.tabIndex === 0).length).toBe(1);
    const cur = radios.find((r) => r.tabIndex === 0)!;
    expect(text(cur)).toBe('Son 30 gün');
    t.nav.mockClear();
    cur.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ from: expect.any(String) }) }));
  });
});
