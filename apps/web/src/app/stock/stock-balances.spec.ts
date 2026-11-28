import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, ApiError, NetworkError, StockBalanceItem } from '@yapi/shared-client';
import { StockBalancesComponent } from './stock-balances';
import { DEFAULT_STOCK_STATE, isCanonicalStock, parseStockQuery, toStockParams } from './stock-query';

const bal = (onHand: string) => ({ onHand, reserved: '0.000', available: onHand });
const item = (id: number, shelf: string, warehouse: string, over: Partial<StockBalanceItem> = {}, transit = '0.000'): StockBalanceItem => ({
  variantId: id,
  sku: 'SKU-' + id,
  isActive: true,
  unit: { unitId: 1, code: 'ADT', name: 'Çuval', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Gri Çimento', brand: null, category: { categoryId: 1, name: 'Çimento' } },
  stock: {
    shelf: bal(shelf),
    warehouse: bal(warehouse),
    inTransit: bal(transit),
    total: (Number(shelf) + Number(warehouse) + Number(transit)).toFixed(3), // test fixture only
    committed: '0.000',
  },
  shelfMinimum: null, warehouseMinimum: null, warehouseProjected: '0.000',
  ...over,
});
const page = (items: StockBalanceItem[], totalCount = items.length) => ({ items, totalCount, page: 1, pageSize: 25 });
const emptyPage = { items: [], totalCount: 0, page: 1, pageSize: 100 };

function api(getStockBalances: unknown) {
  return { getStockBalances, listCategories: vi.fn().mockResolvedValue(emptyPage) };
}

async function setup(getStockBalances: unknown, query: Record<string, string> = {}) {
  const apiFake = api(getStockBalances);
  TestBed.configureTestingModule({
    imports: [StockBalancesComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: apiFake },
      { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(query)) } },
    ],
  });
  const fixture = TestBed.createComponent(StockBalancesComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, el: fixture.nativeElement as HTMLElement, apiFake, router: TestBed.inject(Router) };
}

describe('StockBalancesComponent', () => {
  it('shows a skeleton with a status label while loading', () => {
    TestBed.configureTestingModule({
      imports: [StockBalancesComponent],
      providers: [provideRouter([]), { provide: ApiClient, useValue: api(() => new Promise(() => {})) }],
    });
    const fixture = TestBed.createComponent(StockBalancesComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[role=status]')?.getAttribute('aria-label')).toBe('Stok yükleniyor');
    expect(el.querySelectorAll('.skeleton-row').length).toBeGreaterThan(0);
  });

  it('requests page 1, size 25, variantId sort and no filters by default', async () => {
    const { apiFake } = await setup(vi.fn().mockResolvedValue(page([item(1, '40.000', '320.000')])));
    expect(apiFake.getStockBalances).toHaveBeenCalledWith({
      page: 1, pageSize: 25, sort: 'variantId', categoryId: undefined, isActive: undefined,
    });
  });

  it('belowMinimum from the URL: sent to the API, chip shown, minimums rendered, clear removes it', async () => {
    const rows = [item(7, '2.000', '5.000', { shelfMinimum: '5.000', warehouseMinimum: '10.000', warehouseProjected: '-3.000' })];
    const { apiFake, el } = await setup(vi.fn().mockResolvedValue(page(rows)), { belowMinimum: 'warehouse' });
    expect(apiFake.getStockBalances).toHaveBeenCalledWith(expect.objectContaining({ belowMinimum: 'warehouse' }));
    expect(el.querySelector('.filter-chip')?.textContent).toContain('Depo eşiğinin altında');
    expect(el.textContent).toContain('Raf 2 / min 5');
    expect(el.textContent).toContain('Depo hesaplanan -3 / min 10');
    expect(el.querySelectorAll('.split-min.warn').length).toBe(1);
    expect(parseStockQuery(convertToParamMap({ belowMinimum: 'x' })).belowMinimum).toBeUndefined();
    expect(toStockParams({ ...DEFAULT_STOCK_STATE, belowMinimum: 'shelf' })).toEqual({ belowMinimum: 'shelf' });
  });

  it('renders the summary table: count line, formatted numbers, split bar texts and the inactive badge', async () => {
    const rows = [
      item(10042, '40.000', '320.000'),
      item(10043, '0.000', '12.000', { isActive: false }),
      item(10120, '0.000', '84.500', { unit: { unitId: 2, code: 'M3', name: 'Metreküp', allowsFractionalQuantity: true } }),
      item(10311, '0.000', '0.000'),
      item(10206, '640.000', '1200.000'),
    ];
    const { el } = await setup(vi.fn().mockResolvedValue(page(rows, 5)));
    expect(el.querySelector('.page-sub')?.textContent?.trim()).toBe('5 varyant · raf, depo ve yoldaki miktarlar');
    const trs = Array.from(el.querySelectorAll('tbody tr'));
    expect(trs.length).toBe(5);
    const cells = (i: number) => Array.from(trs[i].querySelectorAll('td')).map((td) => td.textContent?.replace(/\s+/g, ' ').trim());
    expect(cells(0)[0]).toBe('Gri Çimento SKU-10042');
    expect(cells(0).slice(1, 7)).toEqual(['10042', 'Çuval', '40', '320', '0', '360']);
    expect(cells(0)[7]).toBe('%11 rafta');
    expect(cells(1)[0]).toContain('Pasif');
    expect(cells(1)[7]).toBe('Rafta yok');
    expect(cells(2).slice(4, 7)).toEqual(['84,5', '0', '84,5']);
    expect(cells(3)[7]).toBe('Stok yok');
    expect(cells(4).slice(3, 7)).toEqual(['640', '1.200', '0', '1.840']);
    const bars = trs.map((tr) => tr.querySelector('.split')!.getAttribute('aria-label'));
    expect(bars).toEqual([
      'Rafta yüzde 11, depoda yüzde 89',
      'Rafta yok, tamamı depoda',
      'Rafta yok, tamamı depoda',
      'Stok yok',
      'Rafta yüzde 35, depoda yüzde 65',
    ]);
    expect(trs[0].querySelector('.split')!.getAttribute('role')).toBe('img');
    expect(trs[3].querySelectorAll('.split i').length).toBe(0); // empty track
  });

  it('draws a transit segment and names it when transit stock exists', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(page([item(1, '10.000', '10.000', {}, '30.000')])));
    expect(el.querySelector('.split .t')).not.toBeNull();
    expect(el.querySelector('.split')!.getAttribute('aria-label')).toBe('Rafta yüzde 20, depoda yüzde 20, yolda yüzde 60');
  });

  it('zero is shown as "0" in the muted style, never blank', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(page([item(1, '0.000', '12.000')])));
    const q = Array.from(el.querySelectorAll('tbody td.q'));
    expect(q[0].textContent?.trim()).toBe('0');
    expect(q[0].classList.contains('zero')).toBe(true);
    expect(q[1].classList.contains('zero')).toBe(false);
  });

  it('sorting headers carry aria-sort and the caption names the sort', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(page([item(1, '1.000', '1.000')])), { sirala: '-totalOnHand' });
    const sorted = Array.from(el.querySelectorAll('th[aria-sort]')).map((t) => [t.textContent?.trim(), t.getAttribute('aria-sort')]);
    expect(sorted.filter((x) => x[1])).toEqual([['Toplam', 'descending']]);
    expect(el.querySelector('caption')?.textContent).toContain('Toplam (azalan)');
  });

  it('header sort click navigates ascending first, descending on the second click', async () => {
    const { el, fixture, router } = await setup(vi.fn().mockResolvedValue(page([item(1, '1.000', '1.000')])));
    const nav = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    el.querySelectorAll<HTMLButtonElement>('th .th-sort')[2].click(); // Raf
    expect(nav.mock.calls[0][1]?.queryParams).toEqual({ sirala: 'shelfOnHand' });
    nav.mockClear();
    fixture.componentInstance['sort'].set('shelfOnHand');
    fixture.detectChanges();
    el.querySelectorAll<HTMLButtonElement>('th .th-sort')[2].click();
    expect(nav.mock.calls[0][1]?.queryParams).toEqual({ sirala: '-shelfOnHand' });
  });

  it('Ayrıntılı view shows grouped headers and the reserved / available columns', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(page([item(1, '40.000', '320.000')])), { gorunum: 'ayrintili' });
    const groups = Array.from(el.querySelectorAll('th[scope=colgroup]')).map((t) => t.textContent?.trim());
    expect(groups).toEqual(['Raf alanı', 'Depo', 'Yolda']);
    const headers = Array.from(el.querySelectorAll('thead tr:nth-child(2) th')).map((t) => t.textContent?.trim());
    expect(headers).toEqual(['Ürün', 'Varyant No', 'Birim', 'Mevcut', 'Kullanılabilir', 'Minimum', 'Mevcut', 'Rezerve', 'Kullanılabilir', 'Minimum', 'Hesaplanan', 'Miktar', 'Toplam']);
    expect(el.querySelectorAll('tbody td').length).toBe(13);
    expect(el.querySelector('.split')).toBeNull();
    expect(el.querySelector('[aria-pressed=true]')?.textContent?.trim()).toBe('Ayrıntılı');
  });

  it('switching the view only navigates (default Özet is pressed)', async () => {
    const { el, router } = await setup(vi.fn().mockResolvedValue(page([item(1, '1.000', '1.000')])));
    expect(el.querySelector('[aria-pressed=true]')?.textContent?.trim()).toBe('Özet');
    const nav = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    el.querySelectorAll<HTMLButtonElement>('.seg button')[1].click();
    expect(nav.mock.calls[0][1]?.queryParams).toEqual({ gorunum: 'ayrintili' });
  });

  it('passes URL filters to the API and marks pills as set', async () => {
    const { el, apiFake } = await setup(vi.fn().mockResolvedValue(page([item(1, '1.000', '1.000')])), { kategori: '3', durum: 'pasif', sayfa: '2', sirala: 'sku' });
    expect(apiFake.getStockBalances).toHaveBeenCalledWith({ page: 2, pageSize: 25, sort: 'sku', categoryId: 3, isActive: false });
    const set = Array.from(el.querySelectorAll('.filter-pill')).map((p) => p.classList.contains('is-set'));
    expect(set).toEqual([true, true, false]);
  });

  it('filter change resets to page 1 and syncs the URL', async () => {
    const { el, router } = await setup(vi.fn().mockResolvedValue(page([item(1, '1.000', '1.000')])), { sayfa: '3', kategori: '2' });
    const nav = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    const select = el.querySelector<HTMLSelectElement>('#f-active')!;
    select.value = 'active';
    select.dispatchEvent(new Event('change'));
    expect(nav.mock.calls[0][1]?.queryParams).toEqual({ kategori: '2', durum: 'aktif' });
  });

  it('empty without filters: plain message; with filters: message and a reset action', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(page([], 0)));
    expect(el.textContent).toContain('Henüz stok kaydı yok');
    expect(el.querySelector('.state-card button')).toBeNull();

    TestBed.resetTestingModule();
    const filtered = await setup(vi.fn().mockResolvedValue(page([], 0)), { durum: 'pasif' });
    expect(filtered.el.textContent).toContain('Bu filtrelerle eşleşen varyant yok');
    expect(filtered.el.querySelector('.state-card button')?.textContent).toContain('Filtreleri temizle');
  });

  it('error: shows the mapped message and retries on "Tekrar dene"; SERVICE_BUSY has its own text', async () => {
    const fn = vi.fn()
      .mockRejectedValueOnce(new ApiError(503, { code: 'SERVICE_BUSY' } as never, 2))
      .mockResolvedValueOnce(page([item(1, '1.000', '1.000')]));
    const { el, fixture } = await setup(fn);
    expect(el.querySelector('[role=alert]')?.textContent).toContain('Sunucu şu an yoğun');
    el.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(fn).toHaveBeenCalledTimes(2);
    expect(el.querySelector('[role=alert]')).toBeNull();
    expect(el.querySelectorAll('tbody tr').length).toBe(1);
  });

  it('error: network failure offers a retry; 403 and 401 do not', async () => {
    const net = await setup(vi.fn().mockRejectedValue(new NetworkError()));
    expect(net.el.querySelector('[role=alert] button')).not.toBeNull();

    TestBed.resetTestingModule();
    const forbidden = await setup(vi.fn().mockRejectedValue(new ApiError(403, { code: 'FORBIDDEN' } as never)));
    expect(forbidden.el.querySelector('[role=alert]')?.textContent).toContain('Yetkiniz yok');
    expect(forbidden.el.querySelector('[role=alert] button')).toBeNull();

    TestBed.resetTestingModule();
    const unauth = await setup(vi.fn().mockRejectedValue(new ApiError(401, { code: 'UNAUTHENTICATED' } as never)));
    expect(unauth.el.querySelector('[role=alert] button')).toBeNull();
  });

  it('keeps quantity strings as strings in the state', async () => {
    const { fixture } = await setup(vi.fn().mockResolvedValue(page([item(1, '84.500', '0.000')])));
    const rows = fixture.componentInstance['rows']();
    expect(typeof rows[0].item.stock.shelf.onHand).toBe('string');
    expect(rows[0].item.stock.shelf.onHand).toBe('84.500');
  });

  it('pager shows the range and disables Önceki on page 1', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(page([item(1, '1.000', '1.000')], 60)));
    expect(el.querySelector('.pager-count')?.textContent).toContain('1-1 / 60 kayıt');
    expect(el.textContent).toContain('Sayfa 1 / 3');
    const buttons = el.querySelectorAll<HTMLButtonElement>('.pager button');
    expect(buttons[0].disabled).toBe(true);
    expect(buttons[1].disabled).toBe(false);
  });
});

describe('stock URL state', () => {
  const parse = (q: string) => parseStockQuery(convertToParamMap(Object.fromEntries(new URLSearchParams(q))));

  it('defaults and canonical form', () => {
    expect(parse('')).toEqual(DEFAULT_STOCK_STATE);
    expect(toStockParams(DEFAULT_STOCK_STATE)).toEqual({});
  });

  it('round-trips every parameter', () => {
    const state = parse('kategori=3&durum=aktif&sirala=-warehouseOnHand&sayfa=2&gorunum=ayrintili');
    expect(state).toEqual({ categoryId: 3, activeFilter: 'active', sort: '-warehouseOnHand', page: 2, view: 'detail' });
    expect(toStockParams(state)).toEqual({ kategori: '3', durum: 'aktif', sirala: '-warehouseOnHand', sayfa: '2', gorunum: 'ayrintili' });
  });

  it('sanitises bad values and flags the URL as non-canonical', () => {
    const map = convertToParamMap({ sirala: 'salesPrice', sayfa: '0', kategori: 'x', gorunum: 'z' });
    const state = parseStockQuery(map);
    expect(state).toEqual(DEFAULT_STOCK_STATE);
    expect(isCanonicalStock(map, state)).toBe(false);
    expect(isCanonicalStock(convertToParamMap({}), state)).toBe(true);
  });
});
