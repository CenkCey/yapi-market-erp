import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, ApiError, ProductVariantListItem } from '@yapi/shared-client';
import { ProductDetailComponent } from './product-detail';
import { ProductListComponent } from './product-list';

const variant = (id: number, active = true) => ({
  variantId: id,
  sku: 'SKU-' + id,
  salesPrice: '245.50',
  isActive: active,
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Vida', brand: null, category: { categoryId: 1, name: 'Bağlantı' } },
  stock: { shelf: { onHand: '0.000', reserved: '0.000', available: '0.000' }, warehouse: { onHand: '0.000', reserved: '0.000', available: '0.000' }, inTransit: { onHand: '0.000', reserved: '0.000', available: '0.000' }, total: '0.000' },
});
const page = (items: unknown[], totalCount: number) => ({ items, totalCount, page: 1, pageSize: 25 });
const emptyPage = { items: [], totalCount: 0, page: 1, pageSize: 100 };
const problem = (status: number, code: string) => new ApiError(status, { code } as never);

function listApi(listVariants: unknown) {
  return {
    listVariants,
    listCategories: vi.fn().mockResolvedValue(emptyPage),
    listBrands: vi.fn().mockResolvedValue(emptyPage),
  };
}

async function setupList(listVariants: unknown) {
  TestBed.configureTestingModule({
    imports: [ProductListComponent],
    providers: [provideRouter([]), { provide: ApiClient, useValue: listApi(listVariants) }],
  });
  const fixture = TestBed.createComponent(ProductListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

describe('ProductListComponent', () => {
  it('shows loading first', async () => {
    TestBed.configureTestingModule({
      imports: [ProductListComponent],
      providers: [provideRouter([]), { provide: ApiClient, useValue: listApi(() => new Promise(() => {})) }],
    });
    const fixture = TestBed.createComponent(ProductListComponent);
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('yükleniyor');
  });

  it('renders rows with name + SKU, TRY price and inactive badge', async () => {
    const { el } = await setupList(vi.fn().mockResolvedValue(page([variant(1), variant(2, false)], 2)));
    expect(el.querySelectorAll('tbody tr').length).toBe(2);
    expect(el.textContent).toContain('Vida SKU-1');
    expect(el.textContent).toContain('245,50 ₺');
    expect(el.textContent).toContain('Pasif');
  });

  it('uses the Varyant No wording for the column header and sort options', async () => {
    const { el } = await setupList(vi.fn().mockResolvedValue(page([variant(1)], 1)));
    const headers = Array.from(el.querySelectorAll('th')).map((th) => th.textContent?.trim());
    expect(headers[0]).toBe('Ürün');
    expect(headers).toContain('Varyant No');
    const labels = Array.from(el.querySelectorAll('#f-sort option')).map((o) => o.textContent?.trim());
    expect(labels).toContain('Varyant No (artan)');
    expect(labels).toContain('Varyant No (azalan)');
  });

  it('renders the filters as one pill row with inline labels, no card, and the table inside a glass card', async () => {
    const { el } = await setupList(vi.fn().mockResolvedValue(page([variant(1)], 1)));
    const row = el.querySelector('section.filters')!;
    expect(row.getAttribute('aria-label')).toBe('Filtreler');
    expect(row.classList.contains('card')).toBe(false);
    const pills = Array.from(row.querySelectorAll('.filter-pill'));
    expect(pills.map((p) => p.querySelector('label')?.textContent?.trim())).toEqual(['Kategori', 'Marka', 'Durum', 'Sıralama']);
    pills.forEach((p) => {
      const label = p.querySelector('label')!;
      expect(p.querySelector('select')!.id).toBe(label.getAttribute('for'));
    });
    const card = el.querySelector('.glass-card')!;
    expect(card.querySelector('.table-wrap table.grid')).not.toBeNull();
    // rev. 3.1: the pager and the count are the footer of the glass card, after the scrolling table area
    const pager = card.querySelector('nav.pager')!;
    expect(pager).not.toBeNull();
    expect(pager.getAttribute('aria-label')).toBe('Sayfalama');
    expect(card.querySelector('.table-wrap')!.nextElementSibling).toBe(pager);
    expect(pager.querySelector('.pager-count')?.textContent).toContain('1-1 / 1 kayıt');
    expect(el.querySelectorAll('nav.pager').length).toBe(1);
    expect(card.classList.contains('table-card')).toBe(true);
  });

  it('shows the server count under the heading only when the list is ready', async () => {
    const { el } = await setupList(vi.fn().mockResolvedValue(page([variant(1), variant(2)], 2)));
    expect(el.querySelector('.page-head h1')?.textContent).toContain('Ürünler');
    expect(el.querySelector('.page-head .page-sub')?.textContent?.trim()).toBe('1-2 / 2 kayıt');
    expect(el.querySelectorAll('[role=status]').length).toBe(1); // only the footer count announces

    TestBed.resetTestingModule();
    const empty = await setupList(vi.fn().mockResolvedValue(page([], 0)));
    expect(empty.el.querySelector('.page-sub')?.textContent?.trim()).toBe('');
  });

  it('renders the product cell on two lines inside one link (family name, SKU) and styling hooks for the other cells', async () => {
    const { el } = await setupList(vi.fn().mockResolvedValue(page([variant(7)], 1)));
    const link = el.querySelector<HTMLAnchorElement>('tbody td a.product-link')!;
    expect(link.querySelector('.p-name')?.textContent).toBe('Vida');
    expect(link.querySelector('.p-sku')?.textContent).toBe('SKU-7');
    expect(link.textContent).toBe('Vida SKU-7'); // accessible name keeps name + SKU
    expect(el.querySelectorAll('tbody td a').length).toBe(1);
    const cells = el.querySelectorAll('tbody td');
    expect(cells[1].classList.contains('cell-muted')).toBe(true); // Varyant No
    expect(cells[4].classList.contains('cell-muted')).toBe(true); // Birim
    expect(cells[5].classList.contains('cell-price')).toBe(true); // Fiyat
  });

  describe('filter pills mark non-default values with is-set', () => {
    async function pills(query: Record<string, string>) {
      TestBed.configureTestingModule({
        imports: [ProductListComponent],
        providers: [
          provideRouter([]),
          { provide: ApiClient, useValue: listApi(vi.fn().mockResolvedValue(page([variant(1)], 1))) },
          { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(query)) } },
        ],
      });
      const fixture = TestBed.createComponent(ProductListComponent);
      await fixture.whenStable();
      fixture.detectChanges();
      const el = fixture.nativeElement as HTMLElement;
      const set = Array.from(el.querySelectorAll('.filter-pill')).map((p) => p.classList.contains('is-set'));
      return { el, set };
    }

    it('none is set by default', async () => {
      const { set } = await pills({});
      expect(set).toEqual([false, false, false, false]);
    });

    it('category, brand and status become set when they differ from the default', async () => {
      const { set } = await pills({ kategori: '3', marka: '4', durum: 'pasif' });
      expect(set).toEqual([true, true, true, false]);
    });

    it('the sort pill is never highlighted (ordering is not a filter)', async () => {
      const { set } = await pills({ sirala: '-sku' });
      expect(set[3]).toBe(false);
    });
  });

  describe('row click', () => {
    async function rows() {
      const ctx = await setupList(vi.fn().mockResolvedValue(page([variant(7)], 1)));
      const router = TestBed.inject(Router);
      const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
      const navigateByUrl = vi.spyOn(router, 'navigateByUrl').mockResolvedValue(true);
      const row = ctx.el.querySelector<HTMLTableRowElement>('tbody tr')!;
      return { ...ctx, row, navigate, navigateByUrl };
    }
    const click = (target: Element, init: MouseEventInit = {}) =>
      target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, button: 0, ...init }));

    it('navigates when any data cell is clicked', async () => {
      const { row, navigate } = await rows();
      click(row.querySelectorAll('td')[3]);
      expect(navigate).toHaveBeenCalledTimes(1);
      expect(navigate).toHaveBeenCalledWith(['/urunler', 7]);
    });

    it('navigates exactly once when the link itself is clicked', async () => {
      const { row, navigate, navigateByUrl } = await rows();
      row.querySelector<HTMLAnchorElement>('a.product-link')!.click();
      expect(navigate).not.toHaveBeenCalled();
      expect(navigateByUrl).toHaveBeenCalledTimes(1);
    });

    it('does not navigate programmatically for ctrl/meta/shift/alt or non-primary clicks', async () => {
      const { row, navigate } = await rows();
      const cell = row.querySelectorAll('td')[2];
      click(cell, { ctrlKey: true });
      click(cell, { metaKey: true });
      click(cell, { shiftKey: true });
      click(cell, { altKey: true });
      click(cell, { button: 1 });
      expect(navigate).not.toHaveBeenCalled();
    });

    it('ignores clicks on other interactive controls inside the row', async () => {
      const { row, navigate } = await rows();
      const btn = document.createElement('button');
      row.querySelectorAll('td')[1].appendChild(btn);
      click(btn);
      expect(navigate).not.toHaveBeenCalled();
    });

    it('does not navigate when the click was already defaultPrevented', async () => {
      const { row, navigate } = await rows();
      const cell = row.querySelectorAll('td')[2];
      cell.addEventListener('click', (e) => e.preventDefault()); // runs before the row (bubbling)
      click(cell);
      expect(navigate).not.toHaveBeenCalled();
    });

    it('does not navigate while the user is selecting text', async () => {
      const { row, navigate } = await rows();
      const spy = vi.spyOn(window, 'getSelection').mockReturnValue({ toString: () => 'sec' } as unknown as Selection);
      click(row.querySelectorAll('td')[2]);
      expect(navigate).not.toHaveBeenCalled();
      spy.mockReturnValue({ toString: () => '' } as unknown as Selection);
      click(row.querySelectorAll('td')[2]);
      expect(navigate).toHaveBeenCalledTimes(1);
      spy.mockRestore();
    });

    it('ignores clicks inside a label or select ancestor', async () => {
      const { row, navigate } = await rows();
      const label = document.createElement('label');
      const inner = document.createElement('span');
      label.appendChild(inner);
      row.querySelectorAll('td')[1].appendChild(label);
      click(inner);
      const select = document.createElement('select');
      const option = document.createElement('option');
      select.appendChild(option);
      row.querySelectorAll('td')[1].appendChild(select);
      click(option);
      expect(navigate).not.toHaveBeenCalled();
    });

    it('activating the anchor (click, as Enter does) navigates via the router link exactly once', async () => {
      const { row, navigate, navigateByUrl } = await rows();
      const link = row.querySelector<HTMLAnchorElement>('a.product-link')!;
      link.focus();
      link.click();
      expect(navigateByUrl).toHaveBeenCalledTimes(1);
      expect(navigate).not.toHaveBeenCalled();
    });

    it('keeps table semantics, a focusable real link, and row-link styling hook', async () => {
      const { row } = await rows();
      expect(row.getAttribute('role')).toBeNull();
      expect(row.classList.contains('row-link')).toBe(true);
      const link = row.querySelector<HTMLAnchorElement>('a.product-link')!;
      expect(link.getAttribute('href')).toBe('/urunler/7');
      link.focus();
      expect(document.activeElement).toBe(link); // Enter on a focused anchor activates it natively
    });
  });

  it('paginates: next page requests page 2', async () => {
    const list = vi.fn().mockResolvedValue(page([variant(1)], 60));
    const { el, fixture } = await setupList(list);
    expect(el.textContent).toContain('Sayfa 1 / 3');
    const next = Array.from(el.querySelectorAll('button')).find((b) => b.textContent?.includes('Sonraki'))!;
    next.click();
    await fixture.whenStable();
    expect(list).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2, pageSize: 25 }));
  });

  it('shows empty state', async () => {
    const { el } = await setupList(vi.fn().mockResolvedValue(page([], 0)));
    expect(el.textContent).toContain('Henüz ürün kaydı yok');
  });

  it('shows error with retry, and retry reloads', async () => {
    const list = vi.fn().mockRejectedValueOnce(problem(500, 'INTERNAL_ERROR')).mockResolvedValue(page([variant(1)], 1));
    const { el, fixture } = await setupList(list);
    expect(el.querySelector('[role=alert]')).not.toBeNull();
    el.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(el.querySelectorAll('tbody tr').length).toBe(1);
  });

  it('shows no-permission on 403 without retry', async () => {
    const { el } = await setupList(vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')));
    expect(el.textContent).toContain('Yetkiniz yok');
    expect(el.querySelector('[role=alert] button')).toBeNull();
  });

  it('401 shows session message without retry', async () => {
    const { el } = await setupList(vi.fn().mockRejectedValue(problem(401, 'UNAUTHENTICATED')));
    expect(el.textContent).toContain('Oturumunuz');
    expect(el.querySelector('[role=alert] button')).toBeNull();
  });
});

describe('ProductDetailComponent', () => {
  async function setupDetail(id: string, getVariant: unknown) {
    TestBed.configureTestingModule({
      imports: [ProductDetailComponent],
      providers: [
        provideRouter([]),
        { provide: ApiClient, useValue: { getVariant, getStockMovements: vi.fn().mockResolvedValue({ items: [], nextCursor: null }) } },
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ variantId: id })) } },
      ],
    });
    const fixture = TestBed.createComponent(ProductDetailComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('shows not found on 404 VARIANT_NOT_FOUND', async () => {
    const el = await setupDetail('99', vi.fn().mockRejectedValue(problem(404, 'VARIANT_NOT_FOUND')));
    expect(el.querySelector('[role=alert]')?.textContent).toContain('Ürün bulunamadı');
    expect(el.querySelector('[role=alert]')?.textContent).toContain('Bu Varyant No ile kayıtlı bir varyant yok.');
    expect(el.querySelector('[role=alert] a')).toBeNull();
    expect(el.querySelector('a.back-link')?.getAttribute('href')).toBe('/urunler');
  });

  it('back action is a text link with an icon hidden from AT', async () => {
    const el = await setupDetail('5', vi.fn().mockResolvedValue(variant(5)));
    const back = el.querySelector<HTMLAnchorElement>('a.back-link')!;
    expect(back.tagName).toBe('A');
    expect(back.getAttribute('href')).toBe('/urunler');
    expect(back.textContent?.trim()).toBe('Ürünler');
    expect(back.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');
  });

  it('renders the detail as a glass card', async () => {
    const el = await setupDetail('5', vi.fn().mockResolvedValue(variant(5)));
    expect(el.querySelector('article.glass-card')).not.toBeNull();
    expect(el.querySelector('a.back-link')).not.toBeNull();
  });

  it('does not call the API for an invalid id', async () => {
    const get = vi.fn();
    const el = await setupDetail('abc', get);
    expect(get).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Geçersiz Varyant No');
  });

  it('renders the variant', async () => {
    const el = await setupDetail('5', vi.fn().mockResolvedValue(variant(5, false)));
    expect(el.querySelector('h1')?.textContent).toContain('Vida SKU-5');
    expect(el.textContent).toContain('Pasif');
    expect(el.textContent).toContain('245,50 ₺');
    expect(Array.from(el.querySelectorAll('dt')).map((d) => d.textContent?.trim())).toContain('Varyant No');
  });

  it('shows forbidden on 403', async () => {
    const el = await setupDetail('5', vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')));
    expect(el.textContent).toContain('Yetkiniz yok');
  });
});
