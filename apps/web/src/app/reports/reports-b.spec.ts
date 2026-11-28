import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient } from '@yapi/shared-client';
import { of } from 'rxjs';
import { SessionService } from '../core/session.service';
import { SalesListComponent } from '../sales/sales-list';
import { parseSalesRange, salesRangeQuery } from '../sales/sales-range';
import { escapeText, num, toCsv } from './csv';
import { belowMinimum, coverFill, coverTone, minimumTick, parseReportQuery, toReportParams } from './report-query';
import { ReportsComponent } from './reports';

const q = (o: Record<string, string>) => convertToParamMap(o);
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const unit = { unitId: 1, code: 'PCS', name: 'Adet', allowsFractionalQuantity: false };
const item = (over = {}) => ({ variantId: 7, sku: 'BYA-1', productFamilyName: 'Boya', unit, shelfOnHand: '4.000', soldQuantity: '30.000', averagePerDay: '2.000', daysOfCover: 2, shelfMinimum: '6.000', ...over });
const page = (items: unknown[], over = {}) => ({ from: 'a', to: 'b', elapsedDays: 30, items, totalCount: items.length, page: 1, pageSize: 25, ...over });

describe('csv', () => {
  it('uses BOM, semicolon, CRLF, quoted text and decimal comma', () => {
    const out = toCsv([['Ad', 'Ciro'], ['Boya "A"', num('1250.50')], ['x', num('8.000')], ['y', null]]);
    expect(out.startsWith('﻿')).toBe(true);
    expect(out).toContain('"Ad";"Ciro"\r\n');
    expect(out).toContain('"Boya ""A""";1250,5\r\n');
    expect(out).toContain('"x";8\r\n');
    expect(out).toContain('"y";\r\n');
  });
  it('escapes a formula char after leading whitespace and keeps newlines quoted', () => {
    for (const s of [' =1+1', '  @x', '\n=1+1', ' \t-3']) expect(escapeText(s)).toBe(`"'${s}"`);
    expect(escapeText('a =1')).toBe('"a =1"');
    expect(escapeText('line1\nline2')).toBe('"line1\nline2"');
    expect(toCsv([['x\ny']])).toContain('"x\ny"\r\n');
  });
  it('escapes formula injection in text only', () => {
    for (const s of ['=1+1', '+SUM(A1)', '-2', '@cmd', '\tx', '\rx']) expect(escapeText(s)).toBe(`"'${s}"`);
    expect(escapeText('Boya')).toBe('"Boya"');
    expect(toCsv([[num('-5.25')]])).toContain('-5,25'); // numbers are not escaped
  });
});

describe('cover thresholds (D4)', () => {
  it('danger < 3, warn < 7, ok otherwise, none without sales', () => {
    expect([2.9, 3, 6.9, 7, null].map(coverTone)).toEqual(['danger', 'warn', 'warn', 'ok', 'none']);
  });
  it('meter scale is logarithmic (90 days = full) so 7, 30 and 90 days differ; tick is dropped off-scale', () => {
    expect(coverFill(7)).toBeLessThan(coverFill(30));
    expect(coverFill(30)).toBeLessThan(coverFill(90));
    expect(coverFill(90)).toBe(1);
    expect(coverFill(400)).toBe(1);
    expect(coverFill(null)).toBe(0);
    expect(minimumTick('6.000', '2.000')).toBeCloseTo(coverFill(3));
    expect(minimumTick('300.000', '2.000')).toBeNull(); // 150 days, off the scale
    expect(minimumTick(null, '2.000')).toBeNull();
    expect(minimumTick('6.000', '0.000')).toBeNull();
    expect(minimumTick('6.000', null)).toBeNull();
  });
  it('below minimum is at or under the minimum', () => {
    expect(belowMinimum('6.000', '6.000')).toBe(true);
    expect(belowMinimum('7.000', '6.000')).toBe(false);
    expect(belowMinimum('0.000', null)).toBe(false);
  });
});

describe('R4 URL state', () => {
  it('round-trips sort, category and page; page is R4 only', () => {
    const s = parseReportQuery(q({ gorunum: 'raf', sirala: '-satilan', kategori: '3', sayfa: '2' }), '2026-11-27');
    expect(s).toMatchObject({ view: 'raf', coverSort: '-soldQuantity', categoryId: 3, page: 2 });
    expect(toReportParams(s, '2026-11-27')).toMatchObject({ gorunum: 'raf', sirala: '-satilan', kategori: 3, sayfa: 2 });
    expect(toReportParams({ ...s, view: 'ozet' }, '2026-11-27')).toMatchObject({ sayfa: null, sirala: null, kategori: null });
    expect(parseReportQuery(q({ gorunum: 'raf', sirala: 'zzz' }), '2026-11-27')).toMatchObject({ coverSort: 'daysOfCover', page: 1 });
  });
});

async function setup(api: Record<string, unknown>, query: Record<string, string>, permissions = ['Reports.View', 'Stock.Read']) {
  TestBed.configureTestingModule({
    imports: [ReportsComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listCategories: vi.fn().mockResolvedValue({ items: [] }), listBrands: vi.fn().mockResolvedValue({ items: [] }), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ userId: 'm', userName: 'm', permissions }) } },
      { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(query)) } },
    ],
  });
  const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(ReportsComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, el: fixture.nativeElement as HTMLElement, nav };
}

describe('R4 view and CSV', () => {
  it('renders cover, tone, minimum badge, no-sales and requests the contract paging', async () => {
    const get = vi.fn().mockResolvedValue(page([item(), item({ variantId: 8, sku: 'S2', daysOfCover: null, averagePerDay: null, shelfOnHand: '50.000' })]));
    const t = await setup({ getShelfCoverReport: get }, { gorunum: 'raf' });
    expect(get).toHaveBeenCalledWith(expect.objectContaining({ page: 1, pageSize: 25, sort: 'daysOfCover' }));
    expect(text(t.el)).toContain('Minimum altında');
    expect(text(t.el)).toContain('Satış yok');
    expect(t.el.querySelector('.rp-cover')?.getAttribute('data-tone')).toBe('danger');
    expect(t.el.querySelectorAll('.rp-meter-tick').length).toBe(1);
    expect(t.el.querySelector('a[href="/urunler/7"]')).not.toBeNull();
    expect(text(t.el)).not.toContain('Stok kartı'); // no variant filter on /stok (D5)
  });

  it('clamps a page beyond the last to the last page', async () => {
    const get = vi.fn().mockResolvedValue(page([], { totalCount: 60, page: 9 }));
    const t = await setup({ getShelfCoverReport: get }, { gorunum: 'raf', sayfa: '9' });
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ sayfa: 3 }) }));
  });

  it('sorting a header goes through the URL and resets the page', async () => {
    const t = await setup({ getShelfCoverReport: vi.fn().mockResolvedValue(page([item()], { totalCount: 80 })) }, { gorunum: 'raf', sayfa: '2' });
    t.nav.mockClear();
    (Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Satılan') as HTMLButtonElement).click();
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ sirala: 'satilan', sayfa: null }) }));
  });

  it('CSV exports the current page with the right file name and is disabled without data', async () => {
    const t = await setup({ getShelfCoverReport: vi.fn().mockResolvedValue(page([item({ productFamilyName: '=EVIL()' })])) }, { gorunum: 'raf', from: '2026-11-01', to: '2026-11-10' });
    const create = vi.fn().mockReturnValue('blob:x');
    Object.assign(URL, { createObjectURL: create, revokeObjectURL: vi.fn() });
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    const csv = (t.fixture.componentInstance as unknown as { csv(): { name: string; content: string; rows: number } }).csv();
    expect(csv.name).toBe('rapor-raf-2026-11-01_2026-11-10.csv');
    expect(csv.content).toContain(`"'=EVIL()"`);
    expect(csv.rows).toBe(1);
    (t.el.querySelector('.head-actions button') as HTMLButtonElement).click();
    expect(click).toHaveBeenCalled();
    click.mockRestore();
  });

  it('CSV button is disabled without data', async () => {
    const empty = await setup({ getShelfCoverReport: vi.fn().mockResolvedValue(page([], { totalCount: 0 })) }, { gorunum: 'raf' });
    expect((empty.el.querySelector('.head-actions button') as HTMLButtonElement).disabled).toBe(true);
  });

  it('tone is conveyed by text, not only colour', async () => {
    const t = await setup({ getShelfCoverReport: vi.fn().mockResolvedValue(page([item({ daysOfCover: 2 }), item({ variantId: 9, daysOfCover: 5 }), item({ variantId: 10, daysOfCover: 12 })])) }, { gorunum: 'raf' });
    const tones = Array.from(t.el.querySelectorAll('.rp-tone-text')).map((e) => text(e));
    expect(tones).toEqual(['Acil', 'Dikkat']);
    expect(t.el.querySelector('.rp-meter')?.getAttribute('aria-hidden')).toBe('true');
  });

  it('Satışları gör needs Stock.Read', async () => {
    const totals = { completedCount: 1, completedLineCount: 1, completedTotal: '1.00', cancelledCount: 0, cancelledTotal: '0.00', cancelRate: 0 };
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue({ from: 'a', to: 'b', granularity: 'day', totals, buckets: [] }) }, {}, ['Reports.View']);
    expect(t.el.querySelector('.rp-sales-link')).toBeNull();
  });

  it('R1 links to the sales list with the same inclusive range', async () => {
    const totals = { completedCount: 1, completedLineCount: 1, completedTotal: '1.00', cancelledCount: 0, cancelledTotal: '0.00', cancelRate: 0 };
    const t = await setup({ getSalesSummaryReport: vi.fn().mockResolvedValue({ from: 'a', to: 'b', granularity: 'day', totals, buckets: [] }) }, { from: '2026-11-01', to: '2026-11-10' });
    const href = t.el.querySelector('.rp-sales-link a')?.getAttribute('href');
    expect(href).toBe('/satis?from=2026-11-01&to=2026-11-10');
  });
});

describe('sales list date range', () => {
  it('parses the URL and sends an exclusive end', () => {
    expect(parseSalesRange(q({ from: '2026-11-01', to: '2026-11-10' }))).toEqual({ from: '2026-11-01', to: '2026-11-10' });
    expect(parseSalesRange(q({ from: '2026-11-10', to: '2026-11-01' }))).toEqual({ from: '2026-11-10', to: undefined });
    expect(parseSalesRange(q({ from: 'x' }))).toEqual({ from: undefined, to: undefined });
    expect(salesRangeQuery({ from: '2026-11-01', to: '2026-11-30' })).toEqual({ from: '2026-11-01', to: '2026-12-01' });
    expect(salesRangeQuery({ from: undefined, to: undefined })).toEqual({});
  });

  async function list(query: Record<string, string>) {
    const listSales = vi.fn().mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 25 });
    TestBed.configureTestingModule({
      imports: [SalesListComponent],
      providers: [provideRouter([]), { provide: ApiClient, useValue: { listSales } },
        { provide: SessionService, useValue: { currentUser: signal({ userId: 'm', userName: 'm', permissions: ['Stock.Read'] }) } },
        { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(query)) } }],
    });
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(SalesListComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    return { listSales, nav, el: fixture.nativeElement as HTMLElement, fixture };
  }

  it('lists with from and exclusive to, offers clearing', async () => {
    const t = await list({ from: '2026-11-01', to: '2026-11-10' });
    expect(t.listSales).toHaveBeenCalledWith(expect.objectContaining({ from: '2026-11-01', to: '2026-11-11' }));
    (Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Aralığı temizle') as HTMLButtonElement).click();
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: { from: null, to: null } }));
  });

  it('junk or reversed URL dates are not sent to the API', async () => {
    const t = await list({ from: '2026-02-30', to: 'abc' });
    expect(t.listSales.mock.calls[0][0].from).toBeUndefined();
    expect(t.listSales.mock.calls[0][0].to).toBeUndefined();
  });

  it('a reversed URL range drops the end', async () => {
    const r = await list({ from: '2026-11-10', to: '2026-11-01' });
    expect(r.listSales.mock.calls[0][0]).toEqual(expect.objectContaining({ from: '2026-11-10' }));
    expect(r.listSales.mock.calls[0][0].to).toBeUndefined();
  });

  it('a reversed pair shows an error and does not navigate', async () => {
    const t = await list({ from: '2026-11-05' });
    const c = t.fixture.componentInstance as unknown as { onDate(w: 'from' | 'to', v: string): void };
    c.onDate('to', '2026-11-01');
    t.fixture.detectChanges();
    expect(text(t.el)).toContain('Bitiş tarihi başlangıçtan önce olamaz.');
    expect(t.nav).not.toHaveBeenCalled();
  });
});
