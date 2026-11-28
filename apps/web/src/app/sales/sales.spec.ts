import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { SaleDetailComponent } from './sale-detail';
import { estimatedTotal, lineCents, parseQuantity, variantIdFromDetail } from './sales-basket';
import { SalesEntryComponent } from './sales-entry';

type C = Record<string, (...a: unknown[]) => unknown>;

const variant = (id: number, over: Record<string, unknown> = {}) => ({
  variantId: id, sku: 'SKU-' + id, salesPrice: '12.50', isActive: true,
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Çivi ' + id }, stock: { shelf: { onHand: '10.000', reserved: '0.000', available: '10.000' } },
  ...over,
});
const sale = (status = 'COMPLETED') => ({
  saleId: 9001, status, createdAt: '2026-11-10T10:00:00Z', createdBy: { userId: '1', displayName: 'Ayşe' }, cancelledAt: null, cancelledBy: null, cancelReason: null,
  lines: [{ lineId: 1, variantId: 10, sku: 'S', productFamilyName: 'Çivi', unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false }, isActive: true, quantity: '2.000', unitPrice: '12.50' }],
});
const problem = (status: number, code: string, detail = 'd') => new ApiError(status, { code, status, title: 't', detail, type: 'x', traceId: 'z' } as never);

describe('sales-basket', () => {
  it('computes display totals exactly', () => {
    expect(lineCents('12.50', '2.500')).toBe(3125n);
    expect(estimatedTotal([{ unitPrice: '0.10', quantity: '3.000' }, { unitPrice: '0.20', quantity: '1.000' }])).toBe('0.50');
  });
  it('parses quantities by unit', () => {
    expect(parseQuantity('2,5', true)).toBe('2.500');
    expect(parseQuantity('2,5', false)).toBeNull();
    expect(parseQuantity('0', true)).toBeNull();
    expect(parseQuantity('3', false)).toBe('3.000');
  });
  it('extracts the variant from the 409 detail', () => {
    expect(variantIdFromDetail('The shelf stock of variant 10042 is lower')).toBe(10042);
    expect(variantIdFromDetail(undefined)).toBeNull();
  });
});

describe('SalesEntryComponent', () => {
  async function setup(api: Record<string, unknown>) {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: api }] });
    const fixture = TestBed.createComponent(SalesEntryComponent);
    await fixture.whenStable();
    return { c: fixture.componentInstance as unknown as C };
  }
  const add = async (c: C, text: string) => {
    (c['variantText'] as unknown as { set(v: string): void }).set(text);
    await c['addVariant']();
  };
  const lines = (c: C) => (c['lines'] as unknown as () => { qtyText: string; error: string | null }[])();

  it('adds a variant, rejects non-numeric input and increments an existing line', async () => {
    const api = { getVariant: vi.fn().mockResolvedValue(variant(10)) };
    const { c } = await setup(api);
    await add(c, 'abc');
    expect(api.getVariant).not.toHaveBeenCalled();
    await add(c, '10');
    await add(c, '10');
    expect(api.getVariant).toHaveBeenCalledTimes(1);
    expect(lines(c)).toHaveLength(1);
    expect(lines(c)[0].qtyText).toBe('2');
  });

  it('refuses an inactive variant', async () => {
    const { c } = await setup({ getVariant: vi.fn().mockResolvedValue(variant(10, { isActive: false })) });
    await add(c, '10');
    expect(lines(c)).toHaveLength(0);
    expect((c['lookupError'] as unknown as () => string)()).toContain('pasif');
  });

  it('blocks submit above shelf stock without calling the API', async () => {
    const api = { getVariant: vi.fn().mockResolvedValue(variant(10)), createSale: vi.fn() };
    const { c } = await setup(api);
    await add(c, '10');
    c['onQty'](10, '11');
    await c['submit']();
    expect(api.createSale).not.toHaveBeenCalled();
    expect((c['blocker'] as unknown as () => string | null)()).not.toBeNull();
  });

  it('reuses the Idempotency-Key on retry, renews it after an edit, and marks the row on 409', async () => {
    const createSale = vi.fn()
      .mockRejectedValueOnce(problem(409, 'INSUFFICIENT_STOCK', 'The shelf stock of variant 10 is lower than the requested quantity.'))
      .mockRejectedValue(problem(503, 'SERVICE_BUSY'));
    const { c } = await setup({ getVariant: vi.fn().mockResolvedValue(variant(10)), createSale });
    await add(c, '10');
    await c['submit']();
    expect(lines(c)[0].error).toContain('yetersiz');
    c['onQty'](10, '2');
    await c['submit']();
    await c['submit']();
    expect(createSale.mock.calls[2][1]).toBe(createSale.mock.calls[1][1]);
    expect(createSale.mock.calls[1][1]).not.toBe(createSale.mock.calls[0][1]);
    expect(createSale.mock.calls[1][0]).toEqual([{ variantId: 10, quantity: '2.000' }]);
  });

  it('navigates to the sale after success', async () => {
    const createSale = vi.fn().mockResolvedValue({ value: sale(), etag: '"1"', location: null });
    const { c } = await setup({ getVariant: vi.fn().mockResolvedValue(variant(10)), createSale });
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await add(c, '10');
    await c['submit']();
    expect(nav).toHaveBeenCalledWith(['/satis', 9001], { queryParams: { yeni: 1 } });
    expect(c['hasUnsaved']()).toBe(false);
  });
});

describe('SaleDetailComponent', () => {
  async function setup(permissions: string[], api: Record<string, unknown>) {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: ApiClient, useValue: api },
        { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ saleId: '9001' }), queryParamMap: convertToParamMap({}) } } },
      ],
    });
    const fixture = TestBed.createComponent(SaleDetailComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }
  const cancelBtn = (el: HTMLElement) => [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('Satışı iptal et'));

  it('shows cancel only with Sales.Cancel', async () => {
    const getSale = vi.fn().mockResolvedValue({ value: sale(), etag: '"1"' });
    expect(cancelBtn((await setup(['Stock.Read', 'Sales.Create'], { getSale })).el)).toBeUndefined();
    TestBed.resetTestingModule();
    expect(cancelBtn((await setup(['Stock.Read', 'Sales.Cancel'], { getSale })).el)).toBeDefined();
  });

  it('cancels with reason, ETag and key; empty reason does not call', async () => {
    const cancelSale = vi.fn().mockResolvedValue({ value: sale('CANCELLED'), etag: '"2"' });
    const { fixture, el } = await setup(['Stock.Read', 'Sales.Cancel'], { getSale: vi.fn().mockResolvedValue({ value: sale(), etag: '"1"' }), cancelSale });
    cancelBtn(el)!.click();
    fixture.detectChanges();
    const danger = () => [...el.querySelectorAll('.modal button')].find((b) => b.textContent?.trim() === 'İptal et') as HTMLButtonElement;
    danger().click();
    expect(cancelSale).not.toHaveBeenCalled();
    const ta = el.querySelector('textarea')!;
    ta.value = 'Yanlış giriş';
    ta.dispatchEvent(new Event('input'));
    danger().click();
    await fixture.whenStable();
    expect(cancelSale).toHaveBeenCalledWith(9001, 'Yanlış giriş', '"1"', expect.any(String));
  });
});
