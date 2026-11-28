import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, ApiError, StockMovement } from '@yapi/shared-client';
import { StockMovementsComponent } from './movements';
import { dayKey, groupByDay, locationLabel, movementQuantity, referenceLink, referenceText } from './movement-format';
import { isCanonicalMovement, parseMovementQuery, toMovementParams, toMovementsQuery } from './movement-query';

const mv = (id: number, over: Partial<StockMovement> = {}): StockMovement => ({
  movementId: id, movementType: 'OPENING', variantId: 10042, sku: 'CMT', productFamilyName: 'Gri Çimento',
  unit: { unitId: 3, code: 'BAG', name: 'Çuval', allowsFractionalQuantity: false },
  from: 'EXTERNAL_OPENING', to: 'WAREHOUSE', quantity: '320.000', reference: { type: 'OPENING_BALANCE', id: 501, lineId: 1 },
  reversalOfMovementId: null, createdBy: { userId: 'u', displayName: 'Mehmet Demir' }, occurredAt: '2026-11-02T08:15:42Z', ...over,
});

async function setup(get: unknown, query: Record<string, string> = {}) {
  TestBed.configureTestingModule({
    imports: [StockMovementsComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getStockMovements: get } },
      { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(query)) } },
    ],
  });
  const fixture = TestBed.createComponent(StockMovementsComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

describe('movement query', () => {
  it('parses and sanitises filters', () => {
    expect(parseMovementQuery(convertToParamMap({ varyant: '12', konum: 'WAREHOUSE', tur: 'OPENING' }))).toEqual({ variantId: 12, location: 'WAREHOUSE', movementType: 'OPENING' });
    expect(parseMovementQuery(convertToParamMap({ varyant: 'x', konum: 'MOON', tur: 'Z' }))).toEqual({ variantId: undefined, location: undefined, movementType: undefined });
  });
  it('canonical params omit defaults and detect junk', () => {
    const s = parseMovementQuery(convertToParamMap({ konum: 'MOON' }));
    expect(toMovementParams(s)).toEqual({});
    expect(isCanonicalMovement(convertToParamMap({ konum: 'MOON' }), s)).toBe(false);
    expect(isCanonicalMovement(convertToParamMap({}), s)).toBe(true);
  });
  it('builds the API query with page size 25 and the cursor', () => {
    expect(toMovementsQuery({ variantId: 5, location: 'SHELF_AREA', movementType: undefined }, 'c')).toEqual({ pageSize: 25, cursor: 'c', variantId: 5, location: 'SHELF_AREA', movementType: undefined });
  });
});

describe('movement format', () => {
  it('labels known values and shows unknown raw', () => {
    expect(locationLabel('EXTERNAL_OPENING')).toBe('Sistem dışı');
    expect(locationLabel('MOON')).toBe('MOON');
  });
  it('signs quantity from the filtered location view', () => {
    expect(movementQuantity(mv(1), undefined)).toBe('320');
    expect(movementQuantity(mv(1), 'WAREHOUSE')).toBe('+320');
    expect(movementQuantity(mv(1, { from: 'WAREHOUSE', to: 'SHELF_AREA', quantity: '4.500' }), 'WAREHOUSE')).toBe('−4,5');
  });
  it('references: link only for opening balances', () => {
    expect(referenceLink({ type: 'OPENING_BALANCE', id: 5 })).toEqual(['/stok/acilis', '5']);
    expect(referenceLink({ type: 'X', id: 5 })).toBeNull();
    expect(referenceText({ type: 'X', id: 5 })).toBe('X #5');
  });
  it('groups adjacent same-day rows into one group', () => {
    const groups = groupByDay([mv(3), mv(2), mv(1, { occurredAt: '2025-01-15T12:00:00Z' })]);
    expect(groups.map((g) => g.rows.length)).toEqual([2, 1]);
    expect(dayKey('2026-11-02T12:00:00Z')).toBe('2026-11-02');
    // Istanbul is UTC+3 whatever the browser zone: 22:30Z is already the next store day, 20:59Z is not.
    expect(dayKey('2026-11-02T21:00:00Z')).toBe('2026-11-03');
    expect(dayKey('2026-11-02T20:59:00Z')).toBe('2026-11-02');
  });
});

describe('StockMovementsComponent', () => {
  it('shows day-grouped rows with document and product links', async () => {
    const get = vi.fn().mockResolvedValue({ items: [mv(2), mv(1)], nextCursor: null });
    const { el } = await setup(get);
    expect(get).toHaveBeenCalledWith({ pageSize: 25, cursor: undefined, variantId: undefined, location: undefined, movementType: undefined });
    expect(el.querySelectorAll('tbody').length).toBe(1);
    expect(el.querySelector('th[scope=rowgroup]')?.getAttribute('colspan')).toBe('7');
    expect(el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(2);
    expect(el.querySelector('tbody a[href="/stok/acilis/501"]')?.textContent).toContain('Açılış #501');
    expect(el.querySelector('tbody a[href="/urunler/10042"]')).not.toBeNull();
    expect(el.textContent).toContain('Sistem dışı');
    expect(el.textContent).toContain('Tüm hareketler gösterildi.');
  });

  it('tolerates unknown type, location and reference values', async () => {
    const get = vi.fn().mockResolvedValue({ items: [mv(1, { movementType: 'FUTURE_TYPE', from: 'MOON', reference: { type: 'FUTURE_DOC', id: 9, lineId: null } })], nextCursor: null });
    const { el } = await setup(get);
    expect(el.textContent).toContain('FUTURE_TYPE');
    expect(el.textContent).toContain('MOON');
    expect(el.textContent).toContain('FUTURE_DOC #9');
    expect(el.querySelector('tbody td a[href^="/stok/acilis"]')).toBeNull();
  });

  it('loads older movements with the cursor and appends', async () => {
    const get = vi.fn().mockResolvedValueOnce({ items: [mv(2)], nextCursor: 'C1' }).mockResolvedValueOnce({ items: [mv(1)], nextCursor: null });
    const { el, fixture } = await setup(get);
    el.querySelector<HTMLButtonElement>('.mv-foot button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(get.mock.calls[1][0].cursor).toBe('C1');
    expect(el.querySelectorAll('tbody').length).toBe(1);
    expect(el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(2);
    expect(el.querySelector('[aria-live=polite]')?.textContent).toBe('1 hareket daha yüklendi');
  });

  it('restarts from page one with a note on a cursor 400', async () => {
    const bad = new ApiError(400, { code: 'VALIDATION_FAILED', errors: { cursor: ['bad'] } } as never);
    const get = vi.fn().mockResolvedValueOnce({ items: [mv(2)], nextCursor: 'C1' }).mockRejectedValueOnce(bad).mockResolvedValueOnce({ items: [mv(5)], nextCursor: null });
    const { el, fixture } = await setup(get);
    el.querySelector<HTMLButtonElement>('.mv-foot button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(get.mock.calls[2][0].cursor).toBeUndefined();
    expect(el.textContent).toContain('Liste yenilendi, baştan gösteriliyor.');
  });

  it('signs quantities and labels the header under a location filter; empty state otherwise', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue({ items: [mv(1)], nextCursor: null }), { konum: 'WAREHOUSE' });
    expect(el.querySelector('thead')?.textContent).toContain('Miktar (Depo açısından)');
    expect(el.querySelector('td.q')?.textContent).toContain('+320 Çuval');
  });

  it('shows the empty state', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue({ items: [], nextCursor: null }));
    expect(el.textContent).toContain('Henüz stok hareketi yok');
  });

  it('shows an error with retry', async () => {
    const { el } = await setup(vi.fn().mockRejectedValue(new ApiError(500, { code: 'X' } as never)));
    expect(el.querySelector('.alert[role=alert]')?.textContent).toContain('Hareketler yüklenemedi');
    expect(el.querySelector('.alert button')).not.toBeNull();
  });

  it('shows the unit after the quantity and keeps fractions for fractional units', async () => {
    const kg = mv(1, { quantity: '12.500', unit: { unitId: 5, code: 'KG', name: 'Kilogram', allowsFractionalQuantity: true } });
    const { el } = await setup(vi.fn().mockResolvedValue({ items: [kg, mv(2)], nextCursor: null }));
    const cells = Array.from(el.querySelectorAll('td.q')).map((c) => c.textContent?.replace(/s+/g, ' ').trim());
    expect(cells).toEqual(['12,5 Kilogram', '320 Çuval']);
  });

  it('shows the forbidden message without retry', async () => {
    const { el } = await setup(vi.fn().mockRejectedValue(new ApiError(403, { code: 'FORBIDDEN' } as never)));
    expect(el.querySelector('.alert')?.textContent).toContain('Yetkiniz yok');
    expect(el.querySelector('.alert button')).toBeNull();
  });

  it('empty state with filters says no match and offers reset', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue({ items: [], nextCursor: null }), { konum: 'LOSS' });
    expect(el.textContent).toContain('Bu filtrelerle eşleşen hareket yok');
    expect(el.querySelectorAll('.btn').length).toBeGreaterThan(0);
  });

  it('does not show the restart note when the restarted load fails', async () => {
    const bad = new ApiError(400, { code: 'VALIDATION_FAILED', errors: { cursor: ['bad'] } } as never);
    const get = vi.fn().mockResolvedValueOnce({ items: [mv(2)], nextCursor: 'C1' }).mockRejectedValueOnce(bad).mockRejectedValueOnce(new ApiError(500, { code: 'X' } as never));
    const { el, fixture } = await setup(get);
    el.querySelector<HTMLButtonElement>('.mv-foot button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(el.textContent).not.toContain('Liste yenilendi');
    expect(el.querySelector('.alert')?.textContent).toContain('Hareketler yüklenemedi');
  });

  it('renders the variant error alert only for invalid input', async () => {
    const { el, fixture } = await setup(vi.fn().mockResolvedValue({ items: [mv(1)], nextCursor: null }));
    expect(el.querySelector('#f-variant-err')).toBeNull();
    expect(el.querySelector('#f-variant')?.hasAttribute('aria-describedby')).toBe(false);
    const input = el.querySelector<HTMLInputElement>('#f-variant')!;
    input.value = 'abc';
    input.dispatchEvent(new Event('blur'));
    fixture.detectChanges();
    expect(el.querySelector('#f-variant-err')?.getAttribute('role')).toBe('alert');
    expect(input.getAttribute('aria-describedby')).toBe('f-variant-err');
  });
});

describe('reference labels', () => {
  it('known references are Turkish and linked only where a detail screen exists', async () => {
    const { referenceText, referenceLink } = await import('./movement-format');
    expect(referenceText({ type: 'GOODS_RECEIPT', id: 3 })).toBe('Mal kabul #3');
    expect(referenceLink({ type: 'SALE', id: 3 })).toEqual(['/satis', '3']);
    expect(referenceLink({ type: 'GOODS_RECEIPT', id: 3 })).toBeNull();
  });
});
