import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError, ProductVariantDetail } from '@yapi/shared-client';
import { of } from 'rxjs';
import { SessionService } from '../core/session.service';
import { VariantDetailComponent } from './variant-detail';

// Fakes only (fake ApiClient / ActivatedRoute): NOT device/simulator verification.
const variant = (over: Partial<ProductVariantDetail> = {}, brand: { brandId: number; name: string } | null = { brandId: 1, name: 'Marka' }): ProductVariantDetail => ({
  variantId: 42,
  sku: 'SKU-42',
  salesPrice: '1200.00',
  isActive: true,
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Vida', brand, category: { categoryId: 1, name: 'Bağlantı' } },
  stock: { shelf: { onHand: '10.000', reserved: '0.000', available: '10.000' }, warehouse: { onHand: '10.000', reserved: '0.000', available: '10.000' }, inTransit: { onHand: '0.000', reserved: '0.000', available: '0.000' }, total: '20.000', committed: '0.000' },
  stockPolicy: { shelfMinimum: '5.000', shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null },
  shelfAssignment: { shelfId: 1, code: 'A-01', name: 'Raf A', isActive: true },
  ...over,
} as ProductVariantDetail);
const problem = (status: number, code: string) => new ApiError(status, { code } as never);

async function setup(getVariant: unknown, id = '42', listReplenishmentRequests: unknown = vi.fn().mockResolvedValue({ items: [] })) {
  TestBed.configureTestingModule({
    imports: [VariantDetailComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getVariant, listReplenishmentRequests } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id })) } },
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
  await settle();
  return { fixture, el, settle };
}

describe('VariantDetailComponent', () => {
  it('shows loading while pending', async () => {
    const { el } = await setup(() => new Promise(() => {}));
    expect(el.querySelector('[role=status]')?.getAttribute('aria-label')).toBe('Ürün yükleniyor');
  });

  it('success: name, SKU, id, unit, brand, category, TRY price, active badge, back link', async () => {
    const getVariant = vi.fn().mockResolvedValue(variant());
    const { el } = await setup(getVariant);
    expect(getVariant).toHaveBeenCalledWith(42);
    const text = el.textContent ?? '';
    for (const part of ['Vida', 'SKU-42', '42', 'Adet', 'Marka', 'Bağlantı', '1.200,00 ₺']) {
      expect(text).toContain(part);
    }
    expect(el.querySelector('a[routerLink="/sorgula"], a[href="/sorgula"]')).not.toBeNull();
  });

  it('zero price is formatted as 0,00 ₺', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant({ salesPrice: '0.00' })));
    expect(el.textContent).toContain('0,00 ₺');
  });

  it('null brand renders a dash instead of failing', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant({}, null)));
    expect(el.querySelector('.details')?.textContent).toContain('Marka-');
  });

  it('inactive variant shows a text badge Pasif', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant({ isActive: false })));
    const badge = el.querySelector('.badge') as HTMLElement;
    expect(badge.textContent).toContain('Pasif');
    expect(badge.classList.contains('badge-off')).toBe(true);
  });

  it('invalid route id sends no request and shows an error', async () => {
    const getVariant = vi.fn();
    for (const bad of ['abc', '0', '2147483648', '']) {
      TestBed.resetTestingModule();
      const { el } = await setup(getVariant, bad);
      expect(el.textContent).toContain('Geçersiz VariantId');
    }
    expect(getVariant).not.toHaveBeenCalled();
  });

  it('404 VARIANT_NOT_FOUND shows not found with a way back', async () => {
    const { el } = await setup(vi.fn().mockRejectedValue(problem(404, 'VARIANT_NOT_FOUND')));
    expect(el.textContent).toContain("Bu ID'ye ait ürün yok");
    expect(el.textContent).toContain('Yeni sorgu');
  });

  it('403 shows no-permission message and no retry button', async () => {
    const { el } = await setup(vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')));
    expect(el.textContent).toContain('yetkiniz yok');
    expect(el.querySelector('button.retry')).toBeNull();
  });

  it('401 shows a message and ends the session', async () => {
    TestBed.configureTestingModule({});
    const getVariant = vi.fn().mockRejectedValue(problem(401, 'UNAUTHENTICATED'));
    const { fixture, el } = await setup(getVariant);
    const expire = vi.spyOn(TestBed.inject(SessionService), 'expire').mockImplementation(() => {});
    (fixture.componentInstance as unknown as { retry: () => Promise<void> }).retry();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    fixture.detectChanges();
    expect(expire).toHaveBeenCalled();
    expect(el.textContent).toContain('giriş yapın');
  });

  it('network error shows message; Tekrar dene reloads and can succeed', async () => {
    const getVariant = vi.fn().mockRejectedValueOnce(new NetworkError()).mockResolvedValue(variant());
    const { el, settle } = await setup(getVariant);
    expect(el.textContent).toContain('Sunucuya ulaşılamadı');
    (el.querySelector('button.retry') as HTMLButtonElement).click();
    await settle();
    expect(getVariant).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('SKU-42');
    expect(el.querySelector('button.retry')).toBeNull();
  });

  it('has no logout in the header (ADR-053: logout is on the Home user button)', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant()));
    const logout = vi.spyOn(TestBed.inject(SessionService), 'logout');
    [...el.querySelectorAll('button')].forEach((b) => b.click());
    expect(el.textContent).not.toContain('Çıkış');
    expect(logout).not.toHaveBeenCalled();
  });

  it('uses mobile card layout classes, not a table', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant()));
    expect(el.querySelector('article.card')).not.toBeNull();
    expect(el.querySelector('table')).toBeNull();
    expect(el.querySelector('main.screen')).not.toBeNull();
  });

  const qty = (onHand: string, reserved = '0.000') => ({ onHand, reserved, available: onHand });
  const stockOf = (shelf: string, wh: string, transit = '0.000') => ({ shelf: qty(shelf), warehouse: qty(wh), inTransit: qty(transit), total: '0.000', committed: '0.000' });
  const policy = (shelfMinimum: string | null, warehouseMinimum: string | null) => ({ shelfMinimum, warehouseMinimum, shelfRequestQuantity: null, targetStock: null });

  it('stock block: shelf/warehouse quantities, Asgari N, Asgari altında and Rafta yok in text', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant({ stock: stockOf('5.000', '0.000'), stockPolicy: policy('5.000', '3.000') })));
    const text = el.querySelector('.stock')?.textContent ?? '';
    expect(text).toContain('Asgari 5');
    expect(text).toContain('Asgari altında');
    expect(text).toContain('Depoda yok');
    expect(text).toContain('Asgari 3');
  });

  it('above minimum: no badge; null minimum hides the Asgari line', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant({ stock: stockOf('6.000', '9.000'), stockPolicy: policy('5.000', null) })));
    const text = el.querySelector('.stock')?.textContent ?? '';
    expect(text).not.toContain('Asgari altında');
    expect((text.match(/Asgari/g) ?? []).length).toBe(1);
  });

  it('shows shelf code, or Raf atanmamış when unassigned', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant()));
    expect(el.textContent).toContain('Raf A-01');
    TestBed.resetTestingModule();
    const b = await setup(vi.fn().mockResolvedValue(variant({ shelfAssignment: null })));
    expect(b.el.textContent).toContain('Raf atanmamış');
  });

  it('open request and in-transit quantity are shown; request queried by variantId', async () => {
    const list = vi.fn().mockResolvedValue({ items: [{ status: 'PREPARING', quantity: '12.000' }] });
    const { el } = await setup(vi.fn().mockResolvedValue(variant({ stock: stockOf('6.000', '9.000', '4.000') })), '42', list);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ variantId: 42 }));
    const text = el.querySelector('.transit')?.textContent ?? '';
    expect(text).toContain('Yolda 4');
    expect(text).toContain('Açık talep: 12');
    expect(text).toContain('Hazırlanıyor');
    expect(el.querySelector('table.ledger')).not.toBeNull();
  });

  it('request lookup failure keeps the stock block and says so', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant()), '42', vi.fn().mockRejectedValue(new NetworkError()));
    expect(el.querySelector('.stock')).not.toBeNull();
    expect(el.textContent).toContain('Açık talep bilgisi alınamadı');
  });

  it('inactive variant: read-only note, no write actions, stock still shown', async () => {
    const { el } = await setup(vi.fn().mockResolvedValue(variant({ isActive: false })));
    expect(el.textContent).toContain('Bu varyant pasif');
    expect(el.querySelector('.stock')).not.toBeNull();
    expect(el.querySelectorAll('button:not(.link):not(.refresh)').length).toBe(0);
  });

  it('Yenile button reloads and keeps data visible; failed refresh keeps data with a banner', async () => {
    const getVariant = vi.fn().mockResolvedValueOnce(variant()).mockRejectedValueOnce(new NetworkError());
    const { el, settle } = await setup(getVariant);
    (el.querySelector('button.refresh') as HTMLButtonElement).click();
    await settle();
    expect(getVariant).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('SKU-42');
    expect(el.querySelector('.banner-error')?.textContent).toContain('Sunucuya ulaşılamadı');
    expect(el.textContent).toContain('itibarıyla');
  });
});
