import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, StockMovement } from '@yapi/shared-client';
import { ProductDetailComponent } from './product-detail';

const bal = (onHand: string, reserved = '0.000') => ({ onHand, reserved, available: onHand });
const variant = (shelf: string, wh: string, over: object = {}) => ({
  variantId: 7, sku: 'CMT', salesPrice: '10.00', isActive: true,
  unit: { unitId: 3, code: 'BAG', name: 'Çuval', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Çimento', brand: null, category: { categoryId: 1, name: 'K' } },
  stock: { shelf: bal(shelf), warehouse: bal(wh, '2.000'), inTransit: bal('0.000'), committed: '6.000', total: shelf === '0.000' && wh === '0.000' ? '0.000' : '360.000' },
  ...over,
});
const movement = (id: number, type = 'OPENING_BALANCE'): StockMovement => ({
  movementId: id, movementType: 'OPENING', variantId: 7, sku: 'CMT', productFamilyName: 'Çimento',
  unit: { unitId: 3, code: 'BAG', name: 'Çuval', allowsFractionalQuantity: false },
  from: 'EXTERNAL_OPENING', to: 'WAREHOUSE', quantity: '320.000', reference: { type, id: 501, lineId: 1 },
  reversalOfMovementId: null, createdBy: { userId: 'u', displayName: 'Mehmet' }, occurredAt: '2026-11-02T08:15:42Z',
});

async function setup(v: unknown, getStockMovements: unknown) {
  TestBed.configureTestingModule({
    imports: [ProductDetailComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getVariant: vi.fn().mockResolvedValue(v), getStockMovements } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ variantId: '7' })) } },
    ],
  });
  const fixture = TestBed.createComponent(ProductDetailComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return { el: fixture.nativeElement as HTMLElement, fixture };
}

describe('W03 stock block', () => {
  it('shows tiles, unit-aware total, bar caption and recent movements (requested with variantId, pageSize 5)', async () => {
    const get = vi.fn().mockResolvedValue({ items: [movement(9, 'OPENING_BALANCE'), movement(8, 'FUTURE')], nextCursor: null });
    const { el } = await setup(variant('40.000', '320.000'), get);
    expect(get).toHaveBeenCalledWith({ variantId: 7, pageSize: 5 });
    expect(el.querySelector('.stock-block h2')?.textContent).toContain('Toplam 360 Çuval');
    expect(el.querySelectorAll('.tile').length).toBe(3);
    expect(el.querySelector('.tile.t-w')?.textContent).toContain('Rezerve 2');
    expect(el.querySelector('.stock-block')?.textContent).toContain('Ayrılacak (ikmal): 6 Çuval');
    expect(el.querySelector('.split-cap')?.textContent).toContain('%11 raf');
    const links = Array.from(el.querySelectorAll('.stock-block a')).map((a) => a.getAttribute('href'));
    expect(links).toEqual(['/stok/acilis/501', '/stok/hareketler?varyant=7']);
    expect(el.querySelector('.recent')?.textContent).toContain('FUTURE #501');
  });

  it('shows the empty-stock message and the inactive note', async () => {
    const { el } = await setup(variant('0.000', '0.000', { isActive: false }), vi.fn().mockResolvedValue({ items: [], nextCursor: null }));
    expect(el.querySelector('.tile')).toBeNull();
    expect(el.textContent).toContain('Bu varyantın stoğu yok. Raf alanı, depo ve yolda 0 Çuval.');
    expect(el.textContent).toContain('Pasif varyantın stoğu görünür kalır.');
  });

  it('keeps the tiles when movements fail and retries', async () => {
    const get = vi.fn().mockRejectedValueOnce(new Error('x')).mockResolvedValue({ items: [movement(1)], nextCursor: null });
    const { el, fixture } = await setup(variant('40.000', '320.000'), get);
    expect(el.querySelectorAll('.tile').length).toBe(3);
    expect(el.textContent).toContain('Hareketler yüklenemedi');
    el.querySelector<HTMLButtonElement>('.stock-block .btn')!.click();
    await fixture.whenStable();
    expect(get).toHaveBeenCalledTimes(2);
  });

  it('formats fractional units without losing the fraction', async () => {
    const kg = { unitId: 5, code: 'KG', name: 'Kilogram', allowsFractionalQuantity: true };
    const v = variant('0.500', '12.250', { unit: kg });
    v.stock.total = '12.750';
    const get = vi.fn().mockResolvedValue({ items: [{ ...movement(1), unit: kg, quantity: '12.250' }], nextCursor: null });
    const { el } = await setup(v, get);
    expect(el.querySelector('.stock-block h2')?.textContent).toContain('Toplam 12,75 Kilogram');
    expect(el.querySelector('.tile.t-s .tile-n')?.textContent).toBe('0,5');
    expect(el.querySelector('.recent .q')?.textContent).toContain('12,25 Kilogram');
  });
});
