import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, ParamMap, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, ProductVariantDetail } from '@yapi/shared-client';
import { Subject } from 'rxjs';
import { VariantDetailComponent } from './variant-detail';

// Fakes only (fake ApiClient / ActivatedRoute): NOT device/simulator verification.
const variant = {
  variantId: 42,
  sku: 'SKU-42',
  salesPrice: '1200.00',
  isActive: true,
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  stock: { shelf: { onHand: '10.000', reserved: '0.000', available: '10.000' }, warehouse: { onHand: '10.000', reserved: '0.000', available: '10.000' }, inTransit: { onHand: '0.000', reserved: '0.000', available: '0.000' }, total: '20.000', committed: '0.000' },
  stockPolicy: { shelfMinimum: '5.000', shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null },
  shelfAssignment: { shelfId: 1, code: 'A-01', name: 'Raf A', isActive: true },
  productFamily: { productFamilyId: 1, name: 'Vida', brand: null, category: { categoryId: 1, name: 'Kategori' } },
} as ProductVariantDetail;

async function setup(getVariant: unknown, id: string | null = '42') {
  const params = new Subject<ParamMap>();
  TestBed.configureTestingModule({
    imports: [VariantDetailComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getVariant, listReplenishmentRequests: vi.fn().mockResolvedValue({ items: [] }) } },
      { provide: ActivatedRoute, useValue: { paramMap: params } },
    ],
  });
  const fixture = TestBed.createComponent(VariantDetailComponent);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    fixture.detectChanges();
  };
  const navigate = async (next: string) => {
    params.next(convertToParamMap({ id: next }));
    await settle();
  };
  if (id !== null) {
    await navigate(id);
  }
  return { el, navigate, settle };
}

describe('VariantDetailComponent states and races', () => {
  it('a slow response for a previous id never overwrites the invalid state', async () => {
    let resolveFirst!: (v: ProductVariantDetail) => void;
    const getVariant = vi.fn().mockImplementation(() => new Promise<ProductVariantDetail>((r) => (resolveFirst = r)));
    const { el, navigate, settle } = await setup(getVariant, '42');

    await navigate('abc'); // route changes to an invalid id while id 42 is still loading
    expect(el.querySelector('h1')?.textContent).toContain('Geçersiz VariantId');

    resolveFirst(variant);
    await settle();

    expect(el.querySelector('h1')?.textContent).toContain('Geçersiz VariantId');
    expect(el.textContent).not.toContain('SKU-42');
  });

  it('an older response never overwrites the result of a newer id', async () => {
    const resolvers: Array<(v: ProductVariantDetail) => void> = [];
    const getVariant = vi.fn().mockImplementation(() => new Promise<ProductVariantDetail>((r) => resolvers.push(r)));
    const { el, navigate, settle } = await setup(getVariant, '42');

    await navigate('43');
    resolvers[1]!({ ...variant, variantId: 43, sku: 'SKU-43' });
    await settle();
    resolvers[0]!(variant); // late answer for id 42
    await settle();

    expect(el.textContent).toContain('SKU-43');
    expect(el.textContent).not.toContain('SKU-42');
  });

  it.each([
    ['invalid id', null, 'abc', 'Geçersiz VariantId'],
    ['not found', new ApiError(404, { code: 'VARIANT_NOT_FOUND' } as never), '42', "Bu ID'ye ait ürün yok"],
    ['server error', new ApiError(500, { code: 'INTERNAL_ERROR' } as never), '42', 'Ürün yüklenemedi'],
  ])('%s state has exactly one h1', async (_name, error, id, heading) => {
    const getVariant = vi.fn().mockRejectedValue(error);
    const { el } = await setup(getVariant, id);
    const headings = el.querySelectorAll('h1');
    expect(headings.length).toBe(1);
    expect(headings[0]?.textContent).toContain(heading);
  });
});
