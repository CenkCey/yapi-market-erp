import { Location } from '@angular/common';
import { provideLocationMocks } from '@angular/common/testing';
import { TestBed } from '@angular/core/testing';
import { Router, convertToParamMap, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { ApiClient, ApiError, NetworkError, ProductVariantListItem } from '@yapi/shared-client';
import { parseListQuery, toQueryParams } from './list-query';
import { ProductDetailComponent } from './product-detail';
import { ProductListComponent } from './product-list';

const variant = (id: number) => ({
  variantId: id,
  sku: 'SKU-' + id,
  salesPrice: '10.00',
  isActive: true,
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Vida', brand: null, category: { categoryId: 1, name: 'Bağlantı' } },
  stock: { shelf: { onHand: '0.000', reserved: '0.000', available: '0.000' }, warehouse: { onHand: '0.000', reserved: '0.000', available: '0.000' }, inTransit: { onHand: '0.000', reserved: '0.000', available: '0.000' }, total: '0.000' },
});
const page = (items: unknown[], totalCount: number) => ({ items, totalCount, page: 1, pageSize: 25 });
const problem = (status: number, code: string) => new ApiError(status, { code } as never);

interface Options {
  listVariants?: ReturnType<typeof vi.fn>;
  listCategories?: ReturnType<typeof vi.fn>;
  listBrands?: ReturnType<typeof vi.fn>;
  getVariant?: ReturnType<typeof vi.fn>;
}

async function setup(url: string, options: Options = {}) {
  const api = {
    listVariants: options.listVariants ?? vi.fn().mockResolvedValue(page([variant(1)], 1)),
    listCategories: options.listCategories ?? vi.fn().mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 100 }),
    listBrands: options.listBrands ?? vi.fn().mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 100 }),
    getVariant: options.getVariant ?? vi.fn().mockResolvedValue(variant(7)),
    getStockMovements: vi.fn().mockResolvedValue({ items: [], nextCursor: null }),
  };
  TestBed.configureTestingModule({
    providers: [
      provideLocationMocks(),
      provideRouter([
        { path: 'urunler', component: ProductListComponent },
        { path: 'urunler/:variantId', component: ProductDetailComponent },
      ]),
      { provide: ApiClient, useValue: api },
    ],
  });
  const harness = await RouterTestingHarness.create();
  await harness.navigateByUrl(url);
  await harness.fixture.whenStable();
  harness.detectChanges();
  const router = TestBed.inject(Router);
  router.setUpLocationChangeListener(); // TestBed skips initialNavigation, so wire Back/Forward manually
  const el = () => harness.routeNativeElement as HTMLElement;
  const settle = async () => {
    await harness.fixture.whenStable();
    harness.detectChanges();
  };
  const select = async (id: string, value: string) => {
    const s = el().querySelector<HTMLSelectElement>('#' + id)!;
    s.value = value;
    s.dispatchEvent(new Event('change'));
    await settle();
  };
  const button = (text: string) => Array.from(el().querySelectorAll('button')).find((b) => b.textContent?.includes(text))!;
  return { api, harness, router, el, settle, select, button, location: TestBed.inject(Location) };
}

const lastQuery = (fn: ReturnType<typeof vi.fn>) => fn.mock.lastCall![0];

describe('list query parsing', () => {
  const parse = (qs: string) => parseListQuery(convertToParamMap(Object.fromEntries(new URLSearchParams(qs))));

  it('round-trips state to params and back', () => {
    const state = { categoryId: 3, brandId: 4, activeFilter: 'inactive' as const, sort: '-sku' as const, page: 2, pageSize: 50 };
    expect(toQueryParams(state)).toEqual({ kategori: '3', marka: '4', durum: 'pasif', sirala: '-sku', sayfa: '2', boyut: '50' });
    expect(parse('kategori=3&marka=4&durum=pasif&sirala=-sku&sayfa=2&boyut=50')).toEqual(state);
  });

  it('omits defaults', () => {
    expect(toQueryParams(parse(''))).toEqual({});
  });

  it.each([
    ['kategori=abc', 'categoryId'],
    ['kategori=-3', 'categoryId'],
    ['marka=0', 'brandId'],
    ['marka=99999999999', 'brandId'],
  ])('drops invalid id %s', (qs, key) => {
    expect((parse(qs) as unknown as Record<string, unknown>)[key]).toBeUndefined();
  });

  it('falls back to defaults for bad page, size, sort and status', () => {
    const s = parse('sayfa=-5&boyut=500&sirala=evil&durum=x');
    expect(s).toMatchObject({ page: 1, pageSize: 25, sort: 'productFamilyName', activeFilter: 'all' });
    expect(parse('sayfa=99999999999').page).toBe(1);
    expect(parse('boyut=0').pageSize).toBe(25);
    expect(parse('boyut=7').pageSize).toBe(25);
  });
});

describe('ProductList URL state', () => {
  it('fetches once on init and uses default query shape', async () => {
    const { api } = await setup('/urunler');
    expect(api.listVariants).toHaveBeenCalledTimes(1);
    expect(lastQuery(api.listVariants)).toEqual({
      page: 1, pageSize: 25, sort: 'productFamilyName', categoryId: undefined, brandId: undefined, isActive: undefined,
    });
  });

  it('reload (fresh component) restores state from the URL', async () => {
    const { api, el } = await setup('/urunler?kategori=3&marka=4&durum=aktif&sirala=-sku&sayfa=2&boyut=10');
    expect(api.listVariants).toHaveBeenCalledTimes(1);
    expect(lastQuery(api.listVariants)).toEqual({
      page: 2, pageSize: 10, sort: '-sku', categoryId: 3, brandId: 4, isActive: true,
    });
    expect(el().querySelector<HTMLSelectElement>('#f-active')!.value).toBe('active');
    expect(el().querySelector<HTMLSelectElement>('#f-sort')!.value).toBe('-sku');
    expect(el().querySelector<HTMLSelectElement>('#f-size')!.value).toBe('10');
  });

  it('sanitises corrupt params, cleans the URL and fetches once', async () => {
    const { api, router } = await setup('/urunler?kategori=abc&sayfa=-2&boyut=500&sirala=x&durum=y');
    expect(api.listVariants).toHaveBeenCalledTimes(1);
    expect(router.url).toBe('/urunler');
    expect(lastQuery(api.listVariants)).toMatchObject({ page: 1, pageSize: 25, sort: 'productFamilyName' });
  });

  it('filter change writes the URL, resets page to 1 and fetches once', async () => {
    const list = vi.fn().mockResolvedValue(page([variant(1)], 100));
    const { api, router, select } = await setup('/urunler?sayfa=3', { listVariants: list });
    expect(router.url).toBe('/urunler?sayfa=3');
    list.mockClear();
    await select('f-active', 'inactive');
    expect(router.url).toBe('/urunler?durum=pasif');
    expect(api.listVariants).toHaveBeenCalledTimes(1);
    expect(lastQuery(api.listVariants)).toMatchObject({ page: 1, isActive: false });
  });

  it('sort and page size changes reset the page', async () => {
    const list = vi.fn().mockResolvedValue(page([variant(1)], 300));
    const { router, select } = await setup('/urunler?sayfa=4', { listVariants: list });
    await select('f-sort', '-salesPrice');
    expect(router.url).toBe('/urunler?sirala=-salesPrice');
    await select('f-size', '50');
    expect(router.url).toBe('/urunler?sirala=-salesPrice&boyut=50');
  });

  it('pagination writes sayfa and respects bounds', async () => {
    const list = vi.fn().mockResolvedValue(page([variant(1)], 60));
    const { router, el, settle, button } = await setup('/urunler', { listVariants: list });
    expect(button('Önceki').disabled).toBe(true);
    expect(button('Sonraki').disabled).toBe(false);
    button('Sonraki').click();
    await settle();
    expect(router.url).toBe('/urunler?sayfa=2');
    button('Sonraki').click();
    await settle();
    expect(router.url).toBe('/urunler?sayfa=3');
    expect(button('Sonraki').disabled).toBe(true);
    expect(button('Önceki').disabled).toBe(false);
    expect(el().textContent).toContain('Sayfa 3 / 3');
  });

  it('browser Back and Forward re-apply the state without double fetch', async () => {
    const list = vi.fn().mockResolvedValue(page([variant(1)], 100));
    const { location, settle, select, router } = await setup('/urunler', { listVariants: list });
    await select('f-active', 'active');
    expect(list).toHaveBeenCalledTimes(2);
    location.back();
    await new Promise((r) => setTimeout(r, 20));
    await settle();
    expect(router.url).toBe('/urunler');
    expect(list).toHaveBeenCalledTimes(3);
    expect(lastQuery(list).isActive).toBeUndefined();
    location.forward();
    await new Promise((r) => setTimeout(r, 20));
    await settle();
    expect(router.url).toBe('/urunler?durum=aktif');
    expect(list).toHaveBeenCalledTimes(4);
    expect(lastQuery(list).isActive).toBe(true);
  });

  it('a page beyond the last page falls back to the last page once, replacing the URL', async () => {
    const list = vi.fn().mockImplementation(async (q: { page: number }) =>
      q.page > 2 ? page([], 30) : page([variant(1)], 30));
    const { router, el } = await setup('/urunler?sayfa=9', { listVariants: list });
    expect(list).toHaveBeenCalledTimes(2);
    expect(router.url).toBe('/urunler?sayfa=2');
    expect(el().textContent).toContain('Sayfa 2 / 2');
  });

  it('clearing filters returns to the default URL', async () => {
    const { router, settle, button } = await setup('/urunler?kategori=3&durum=aktif');
    button('Filtreleri temizle').click();
    await settle();
    expect(router.url).toBe('/urunler');
  });

  it('shows the filtered empty state with a way to clear', async () => {
    const { el, button } = await setup('/urunler?durum=pasif', { listVariants: vi.fn().mockResolvedValue(page([], 0)) });
    expect(el().textContent).toContain('Seçili filtrelere uyan ürün yok');
    expect(button('Filtreleri temizle')).toBeDefined();
  });

  it('shows a distinct network error with retry that refetches', async () => {
    const list = vi.fn().mockRejectedValueOnce(new NetworkError()).mockResolvedValue(page([variant(1)], 1));
    const { el, settle, button } = await setup('/urunler', { listVariants: list });
    expect(el().querySelector('[role=alert]')?.textContent).toContain('Sunucuya ulaşılamadı');
    button('Tekrar dene').click();
    await settle();
    expect(list).toHaveBeenCalledTimes(2);
    expect(el().querySelectorAll('tbody tr').length).toBe(1);
  });

  it('shows 403 without retry and API error with retry', async () => {
    const forbidden = await setup('/urunler', { listVariants: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    expect(forbidden.el().textContent).toContain('Yetkiniz yok');
    expect(forbidden.el().querySelector('[role=alert] button')).toBeNull();
    TestBed.resetTestingModule();

    const list = vi.fn().mockRejectedValueOnce(problem(500, 'INTERNAL')).mockResolvedValue(page([variant(1)], 1));
    const api = await setup('/urunler', { listVariants: list });
    expect(api.el().querySelector('[role=alert]')).not.toBeNull();
    api.button('Tekrar dene').click();
    await api.settle();
    expect(list).toHaveBeenCalledTimes(2);
    expect(api.el().querySelector('[role=alert]')).toBeNull();
    expect(api.el().querySelectorAll('tbody tr').length).toBe(1);
  });

  it('select reflects ?kategori while options are still pending', async () => {
    const never = vi.fn().mockReturnValue(new Promise(() => undefined));
    const { el } = await setup('/urunler?kategori=3&marka=4', { listCategories: never, listBrands: never });
    expect(el().querySelector<HTMLSelectElement>('#f-category')!.value).toBe('3');
    expect(el().querySelector<HTMLSelectElement>('#f-brand')!.value).toBe('4');
  });

  it('keeps loaded categories when brands fail and shows the id fallback for brands', async () => {
    const cats = vi.fn().mockResolvedValue({ items: [{ categoryId: 3, name: 'Boya' }], totalCount: 1, page: 1, pageSize: 100 });
    const { el } = await setup('/urunler?kategori=3&marka=4', { listCategories: cats, listBrands: vi.fn().mockRejectedValue(problem(500, 'X')) });
    expect(el().querySelector<HTMLSelectElement>('#f-category')!.selectedOptions[0].textContent).toContain('Boya');
    expect(el().querySelector<HTMLSelectElement>('#f-brand')!.selectedOptions[0].textContent).toContain('Marka #4');
    expect(el().textContent).toContain('seçenekleri yüklenemedi');
  });

  it('ignores an older slow response that arrives after a newer one', async () => {
    let resolveOld!: (v: unknown) => void;
    const list = vi.fn().mockImplementation((q: { page: number }) =>
      q.page === 1 ? new Promise((r) => (resolveOld = r)) : Promise.resolve(page([variant(2)], 60)));
    const { router, settle, el } = await setup('/urunler', { listVariants: list });
    await router.navigateByUrl('/urunler?sayfa=2');
    await settle();
    resolveOld(page([variant(1)], 60));
    await settle();
    expect(el().textContent).toContain('SKU-2');
    expect(el().textContent).not.toContain('SKU-1');
  });

  it('canonicalises duplicate params with a single fetch', async () => {
    const list = vi.fn().mockResolvedValue(page([variant(1)], 100));
    const { router } = await setup('/urunler?sayfa=2&sayfa=3', { listVariants: list });
    expect(list).toHaveBeenCalledTimes(1);
    expect(router.url.match(/sayfa=/g)?.length ?? 0).toBeLessThanOrEqual(1);
  });

  it('does not navigate when a past-the-end response arrives after destroy', async () => {
    let resolve!: (v: unknown) => void;
    const list = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const { router, harness } = await setup('/urunler?sayfa=9', { listVariants: list });
    const spy = vi.spyOn(router, 'navigate');
    harness.fixture.destroy();
    resolve(page([], 30));
    await new Promise((r) => setTimeout(r));
    expect(spy).not.toHaveBeenCalled();
  });

  it('shows an error with retry when the redirect to the last page is cancelled', async () => {
    const list = vi.fn().mockResolvedValue(page([], 30));
    const { router, el, settle } = await setup('/urunler', { listVariants: list });
    vi.spyOn(router, 'navigate').mockResolvedValue(false);
    await router.navigateByUrl('/urunler?sayfa=9');
    await settle();
    expect(el().querySelector('[role=alert]')?.textContent).toContain('yüklenemedi');
    expect(el().querySelector('[role=alert] button')).not.toBeNull();
  });

  it('shows an error instead of an empty table when items are empty but totalCount > 0', async () => {
    const { el } = await setup('/urunler', { listVariants: vi.fn().mockResolvedValue(page([], 5)) });
    expect(el().querySelector('[role=alert]')).not.toBeNull();
    expect(el().querySelector('tbody')).toBeNull();
  });

  it('loads category and brand options across more than 100 entries', async () => {
    const make = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, i) => ({ categoryId: from + i, name: 'K' + (from + i) }));
    const cats = vi.fn().mockImplementation(async (q: { page: number }) =>
      q.page === 1 ? { items: make(1, 100), totalCount: 230, page: 1, pageSize: 100 }
        : q.page === 2 ? { items: make(101, 200), totalCount: 230, page: 2, pageSize: 100 }
          : { items: make(201, 230), totalCount: 230, page: 3, pageSize: 100 });
    const { el } = await setup('/urunler?kategori=230', { listCategories: cats });
    expect(cats).toHaveBeenCalledTimes(3);
    expect(el().querySelectorAll('#f-category option').length).toBe(231);
    expect(el().querySelector<HTMLSelectElement>('#f-category')!.value).toBe('230');
    expect(el().textContent).not.toContain('eksik olabilir');
  });

  it('shows a notice when the option list hits the safety cap', async () => {
    const cats = vi.fn().mockImplementation(async (q: { page: number }) => ({
      items: [{ categoryId: q.page, name: 'K' + q.page }], totalCount: 100000, page: q.page, pageSize: 100,
    }));
    const { el } = await setup('/urunler', { listCategories: cats });
    expect(cats).toHaveBeenCalledTimes(50);
    expect(el().textContent).toContain('eksik olabilir');
  });

  it('reports failed option loading', async () => {
    const { el } = await setup('/urunler', { listBrands: vi.fn().mockRejectedValue(problem(500, 'X')) });
    expect(el().textContent).toContain('seçenekleri yüklenemedi');
  });

  it('keeps an unknown category id from the URL visible in the select', async () => {
    const { el } = await setup('/urunler?kategori=555');
    expect(el().querySelector<HTMLSelectElement>('#f-category')!.value).toBe('555');
  });
});

describe('list <-> detail round trip', () => {
  it('row link keeps the plain detail route; detail back link carries the list query', async () => {
    const { harness, router, settle, el } = await setup('/urunler?kategori=3&sayfa=2&boyut=10');
    const link = el().querySelector<HTMLAnchorElement>('a.product-link')!;
    expect(link.getAttribute('href')).toBe('/urunler/1');
    await router.navigateByUrl('/urunler/1');
    await settle();
    const back = harness.routeNativeElement!.querySelector<HTMLAnchorElement>('a.back-link')!;
    expect(back.getAttribute('href')).toBe('/urunler?kategori=3&sayfa=2&boyut=10');
  });

  it('detail back link falls back to /urunler without prior list state', async () => {
    const { harness } = await setup('/urunler/7');
    expect(harness.routeNativeElement!.querySelector('a.back-link')!.getAttribute('href')).toBe('/urunler');
  });

  it('list restores the same state after going to detail and back', async () => {
    const { api, router, settle, location } = await setup('/urunler?durum=aktif&sayfa=2');
    await router.navigateByUrl('/urunler/1');
    await settle();
    location.back();
    await new Promise((r) => setTimeout(r, 20));
    await settle();
    expect(router.url).toBe('/urunler?durum=aktif&sayfa=2');
    expect(lastQuery(api.listVariants)).toMatchObject({ page: 2, isActive: true });
  });
});

describe('ProductDetail states', () => {
  it('invalid id has an h1 and does not call the API', async () => {
    const { harness, api } = await setup('/urunler/abc');
    expect(api.getVariant).not.toHaveBeenCalled();
    expect(harness.routeNativeElement!.querySelector('h1')?.textContent).toContain('Geçersiz Varyant No');
  });

  it('not found shows an h1', async () => {
    const { harness } = await setup('/urunler/9', { getVariant: vi.fn().mockRejectedValue(problem(404, 'VARIANT_NOT_FOUND')) });
    expect(harness.routeNativeElement!.querySelector('h1')?.textContent).toContain('Ürün bulunamadı');
  });

  it('network error shows h1, distinct message and retry; 403 has no retry', async () => {
    const net = await setup('/urunler/9', { getVariant: vi.fn().mockRejectedValue(new NetworkError()) });
    const root = net.harness.routeNativeElement!;
    expect(root.querySelector('h1')?.textContent).toContain('Ürün yüklenemedi');
    expect(root.textContent).toContain('Sunucuya ulaşılamadı');
    expect(root.querySelector('[role=alert] button')).not.toBeNull();
    TestBed.resetTestingModule();

    const forbidden = await setup('/urunler/9', { getVariant: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    const alert = forbidden.harness.routeNativeElement!.querySelector('[role=alert]')!;
    expect(alert.textContent).toContain('Yetkiniz yok');
    expect(alert.querySelector('button')).toBeNull();
  });
});
