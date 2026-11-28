import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient } from '@yapi/shared-client';
import { ProductDetailComponent } from './product-detail';

const bal = { onHand: '0.000', reserved: '0.000', available: '0.000' };
const variant = (over: object) => ({
  variantId: 7, sku: 'CMT', salesPrice: '10.00', isActive: true, attributeValues: [],
  unit: { unitId: 3, code: 'KG', name: 'Kilogram', allowsFractionalQuantity: true },
  productFamily: { productFamilyId: 1, name: 'Çimento', brand: null, category: { categoryId: 1, name: 'K' } },
  stock: { shelf: bal, warehouse: bal, inTransit: bal, total: '0.000' },
  ...over,
});

async function render(v: unknown) {
  TestBed.configureTestingModule({
    imports: [ProductDetailComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getVariant: vi.fn().mockResolvedValue(v), getStockMovements: vi.fn().mockResolvedValue({ items: [], nextCursor: null }) } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ variantId: '7' })) } },
    ],
  });
  const fixture = TestBed.createComponent(ProductDetailComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return (fixture.nativeElement as HTMLElement).querySelector('.details')!.textContent!.replace(/\s+/g, ' ');
}

describe('W03 shelf and stock policy', () => {
  it('flags an unassigned variant "Rafsız" and shows unset policy as Tanımsız', async () => {
    const t = await render(variant({ shelfAssignment: null, stockPolicy: { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null } }));
    expect(t).toContain('Rafsız');
    expect(t).toContain('Raf minimumuTanımsız');
  });

  it('shows the shelf and formatted policy quantities with the unit', async () => {
    const t = await render(variant({
      shelfAssignment: { shelfId: 1, code: 'A-1', name: 'Boya rafı', isActive: true },
      stockPolicy: { shelfMinimum: '10.000', shelfRequestQuantity: '2.500', warehouseMinimum: null, targetStock: '1000.000' },
    }));
    expect(t).toContain('A-1 - Boya rafı');
    expect(t).toContain('Raf minimumu10 Kilogram');
    expect(t).toContain('Raf talep miktarı2,5 Kilogram');
    expect(t).toContain('Depo hedef stoğu1.000 Kilogram');
  });
});
