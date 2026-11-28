import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { of } from 'rxjs';
import { permissionGuard } from '../core/permission.guard';
import { SessionService } from '../core/session.service';
import { visibleNavItems } from '../shell/nav-items';
import { RequestDetailComponent } from './request-detail';
import { RequestsListComponent } from './requests-list';
import { deltaText, parseQuantityInput, toInput } from './status';

// Fakes only: NOT device/simulator verification.
const req = (over: Record<string, unknown> = {}) => ({
  replenishmentRequestId: 7, variantId: 42, sku: 'S', productFamilyName: 'Vida', status: 'CREATED', quantity: '10.000',
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  shelfQuantityAtTrigger: '2.000', shelfMinimumAtTrigger: '5.000', shipped: '0.000', ...over,
});
const ok = (value: unknown, etag = '"e1"') => ({ value, etag });
const err = (status: number, code: string) => new ApiError(status, { code } as never);
const perms = ['Stock.Read', 'Replenishment.Edit'];

async function setup(api: Record<string, unknown>, permissions = perms) {
  TestBed.configureTestingModule({
    imports: [RequestDetailComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      { provide: SessionService, useValue: { currentUser: () => ({ permissions }), expire: vi.fn() } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id: '7' })) } },
    ],
  });
  const f = TestBed.createComponent(RequestDetailComponent);
  const el = f.nativeElement as HTMLElement;
  const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
  await settle();
  const type = async (v: string) => { const i = el.querySelector('#qty') as HTMLInputElement; i.value = v; i.dispatchEvent(new Event('input')); await settle(); };
  const click = async (label: string) => { [...el.querySelectorAll('button')].find((b) => b.textContent?.includes(label) || b.getAttribute('aria-label') === label)!.click(); await settle(); };
  return { el, settle, type, click };
}

describe('M05 request detail', () => {
  it('sends If-Match ETag from the GET and shows the result', async () => {
    const change = vi.fn().mockResolvedValue(ok(req({ quantity: '12.000' }), '"e2"'));
    const { el, type, click } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())), changeReplenishmentQuantity: change });
    await type('12');
    await click('Kaydet');
    expect(change).toHaveBeenCalledWith(7, '12.000', '"e1"');
    expect(el.textContent).toContain('Miktar güncellendi');
  });

  it('same quantity is a no-op without a call, with feedback', async () => {
    const change = vi.fn();
    const { click, el } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())), changeReplenishmentQuantity: change });
    await click('Kaydet');
    expect(change).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Miktar değişmedi');
  });

  it('double tap sends one call', async () => {
    let done!: (v: unknown) => void;
    const change = vi.fn().mockReturnValue(new Promise((r) => (done = r)));
    const { type, settle, el } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())), changeReplenishmentQuantity: change });
    await type('11');
    const b = [...el.querySelectorAll('button')].find((x) => x.textContent?.includes('Kaydet'))!;
    b.click(); b.click();
    await settle();
    expect(change).toHaveBeenCalledTimes(1);
    done(ok(req({ quantity: '11.000' })));
  });

  it('STALE_VERSION reloads, keeps typed value, uses the new ETag next time', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ quantity: '15.000' }), '"e9"'));
    const change = vi.fn().mockRejectedValueOnce(err(409, 'STALE_VERSION')).mockResolvedValue(ok(req({ quantity: '12.000' }), '"e10"'));
    const { el, type, click } = await setup({ getReplenishmentRequest: get, changeReplenishmentQuantity: change });
    await type('12');
    await click('Kaydet');
    expect(get).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('başka bir cihazda değişti');
    expect((el.querySelector('#qty') as HTMLInputElement).value).toBe('12');
    await click('Kaydet');
    expect(change).toHaveBeenLastCalledWith(7, '12.000', '"e9"');
  });

  it('REQUEST_LOCKED explains and goes read-only', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ status: 'PREPARING' })));
    const { el, type, click } = await setup({ getReplenishmentRequest: get, changeReplenishmentQuantity: vi.fn().mockRejectedValue(err(409, 'REQUEST_LOCKED')) });
    await type('12');
    await click('Kaydet');
    expect(el.textContent).toContain('Depo hazırlığı başladı');
    expect(el.querySelector('#qty')).toBeNull();
  });

  it('FRACTION_NOT_ALLOWED shows an inline error by the field', async () => {
    const frac = req({ unit: { unitId: 2, code: 'KG', name: 'Kg', allowsFractionalQuantity: true } });
    const { el, type, click } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(frac)), changeReplenishmentQuantity: vi.fn().mockRejectedValue(err(409, 'FRACTION_NOT_ALLOWED')) });
    await type('2,5');
    await click('Kaydet');
    expect(el.querySelector('#qty-err')?.textContent).toContain('ondalık');
    expect(el.querySelector('#reason')).toBeNull();
    expect(el.querySelector('#qty')?.getAttribute('aria-invalid')).toBe('true');
  });

  it('INVALID_STATE_TRANSITION reloads with a status message', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ status: 'CANCELLED' })));
    const { el, click } = await setup({ getReplenishmentRequest: get, cancelReplenishmentRequest: vi.fn().mockRejectedValue(err(409, 'INVALID_STATE_TRANSITION')) });
    await click('İptal');
    (el.querySelector('#reason') as HTMLInputElement).value = 'x';
    (el.querySelector('#reason') as HTMLInputElement).dispatchEvent(new Event('input'));
    await click('Evet, iptal et');
    expect(el.textContent).toContain('Talebin durumu değişti');
  });

  it('cancel needs a reason, then sends it with If-Match', async () => {
    const cancel = vi.fn().mockResolvedValue(ok(req({ status: 'CANCELLED' }), '"e2"'));
    const { el, settle, click } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())), cancelReplenishmentRequest: cancel });
    await click('İptal');
    await click('Evet, iptal et');
    expect(cancel).not.toHaveBeenCalled();
    const r = el.querySelector('#reason') as HTMLInputElement;
    r.value = 'gereksiz'; r.dispatchEvent(new Event('input')); await settle();
    await click('Evet, iptal et');
    expect(cancel).toHaveBeenCalledWith(7, 'gereksiz', '"e1"');
    expect(el.textContent).toContain('Talep iptal edildi');
    expect(el.textContent).toContain('Talebin durumu: İptal edildi');
    expect(el.textContent).not.toContain('CANCELLED');
  });

  it('edit disabled when not CREATED', async () => {
    const { el } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req({ status: 'SHIPPED' }))) });
    expect(el.querySelector('#qty')).toBeNull();
    expect(el.textContent).toContain('değiştirilemez');
  });

  it('403 on write makes the screen read-only', async () => {
    const { el, type, click } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())), changeReplenishmentQuantity: vi.fn().mockRejectedValue(err(403, 'FORBIDDEN')) });
    await type('12');
    await click('Kaydet');
    expect(el.textContent).toContain('yetkiniz yok');
    expect(el.querySelector('#qty')).toBeNull();
  });
});

describe('M05 review fixes', () => {
  it('Stock.Read-only role gets a read-only view', async () => {
    const { el } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())) }, ['Stock.Read']);
    expect(el.textContent).toContain('Vida');
    expect(el.querySelector('#qty')).toBeNull();
    expect(el.textContent).toContain('yetkiniz yok');
  });

  it('403 on initial load shows an error, not a blank screen', async () => {
    const { el } = await setup({ getReplenishmentRequest: vi.fn().mockRejectedValue(err(403, 'FORBIDDEN')) });
    expect(el.querySelector('[role=alert]')?.textContent).toContain('yetkiniz yok');
  });

  it('offline on load shows retry', async () => {
    const { el } = await setup({ getReplenishmentRequest: vi.fn().mockRejectedValue(new NetworkError('x')) });
    expect(el.querySelector('[role=alert]')?.textContent).toContain('Sunucuya ulaşılamadı');
    expect(el.textContent).toContain('Tekrar dene');
  });

  it.each([412, 428])('%i is handled like a stale version', async (status) => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ quantity: '15.000' }), '"e9"'));
    const { el, type, click } = await setup({ getReplenishmentRequest: get, changeReplenishmentQuantity: vi.fn().mockRejectedValue(err(status, 'X')) });
    await type('12');
    await click('Kaydet');
    expect(get).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('başka bir cihazda değişti');
  });

  it('lost response: says outcome unknown and reloads', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req()));
    const { el, type, click } = await setup({ getReplenishmentRequest: get, changeReplenishmentQuantity: vi.fn().mockRejectedValue(new NetworkError('x')) });
    await type('12');
    await click('Kaydet');
    expect(get).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('sonucu bilinmiyor');
    expect(el.textContent).not.toContain('gönderilmedi');
  });

  it('lost response but server already has the typed value: saved', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ quantity: '12.000' }), '"e2"'));
    const { el, type, click } = await setup({ getReplenishmentRequest: get, changeReplenishmentQuantity: vi.fn().mockRejectedValue(new NetworkError('x')) });
    await type('12');
    await click('Kaydet');
    expect(el.textContent).toContain('Miktar kaydedildi');
  });

  it('stale then equal quantity: saved; stale then not CREATED: shows status', async () => {
    const a = await setup({
      getReplenishmentRequest: vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ quantity: '12.000' }))),
      changeReplenishmentQuantity: vi.fn().mockRejectedValue(err(409, 'STALE_VERSION')),
    });
    await a.type('12');
    await a.click('Kaydet');
    expect(a.el.textContent).toContain('Miktar kaydedildi');
    TestBed.resetTestingModule();
    const b = await setup({
      getReplenishmentRequest: vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValueOnce(ok(req({ status: 'PREPARING', quantity: '10.000' }))),
      changeReplenishmentQuantity: vi.fn().mockRejectedValue(err(409, 'STALE_VERSION')),
    });
    await b.type('12');
    await b.click('Kaydet');
    expect(b.el.textContent).toContain('Hazırlanıyor');
    expect(b.el.textContent).not.toContain('başka bir cihazda');
  });

  it('refresh replaces an untouched draft but not a typed one; delta line shows', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(req())).mockResolvedValue(ok(req({ quantity: '20.000' })));
    const { el, settle, type, click } = await setup({ getReplenishmentRequest: get });
    await click('Yenile');
    expect((el.querySelector('#qty') as HTMLInputElement).value).toBe('20');
    await type('25');
    expect(el.textContent).toContain('Değişiklik +5');
    await click('Yenile');
    expect((el.querySelector('#qty') as HTMLInputElement).value).toBe('25');
    void settle;
  });

  it('cancel reason error is separate from the quantity field', async () => {
    const { el, click } = await setup({ getReplenishmentRequest: vi.fn().mockResolvedValue(ok(req())) });
    await click('İptal');
    await click('Evet, iptal et');
    expect(el.querySelector('#reason')?.getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('#qty')).toBeNull(); // cancel is its own step (M05c): no keypad, no Kaydet in the primary slot
    await click('Vazgeç');
    expect(el.querySelector('#reason')).toBeNull();
    expect(el.querySelector('#qty')?.getAttribute('aria-invalid')).toBeNull();
  });

  it('404 navigates to the list', async () => {
    TestBed.configureTestingModule({ providers: [] });
    TestBed.resetTestingModule();
    const nav = vi.spyOn(Router.prototype, 'navigate').mockResolvedValue(true);
    await setup({ getReplenishmentRequest: vi.fn().mockRejectedValue(err(404, 'NOT_FOUND')) });
    expect(nav).toHaveBeenCalledWith(['/talepler'], expect.anything());
    nav.mockRestore();
  });

  it('list: error and 403 states', async () => {
    for (const [e, text] of [[new NetworkError('x'), 'Tekrar dene'], [err(403, 'FORBIDDEN'), 'Ana sayfaya dön']] as const) {
      TestBed.resetTestingModule();
      TestBed.configureTestingModule({ imports: [RequestsListComponent], providers: [provideRouter([]),
        { provide: SessionService, useValue: { expire: vi.fn() } },
        { provide: ApiClient, useValue: { listReplenishmentRequests: vi.fn().mockRejectedValue(e) } }] });
      const f = TestBed.createComponent(RequestsListComponent);
      f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges();
      const el = f.nativeElement as HTMLElement;
      expect(el.querySelector('[role=alert]')).not.toBeNull();
      expect(el.textContent).toContain(text);
    }
  });
});

describe('M05 list, dock, guard, parsing', () => {
  it('list shows empty state and cards', async () => {
    TestBed.configureTestingModule({ imports: [RequestsListComponent], providers: [provideRouter([]),
      { provide: SessionService, useValue: { expire: vi.fn() } },
      { provide: ApiClient, useValue: { listReplenishmentRequests: vi.fn().mockResolvedValueOnce({ items: [] }).mockResolvedValue({ items: [req()] }) } }] });
    const f = TestBed.createComponent(RequestsListComponent);
    const el = f.nativeElement as HTMLElement;
    const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
    await settle();
    expect(el.textContent).toContain('Açık talep yok');
    (el.querySelector('button') as HTMLButtonElement).click();
    await settle();
    expect(el.textContent).toContain('Vida');
  });

  it('dock item and guard need Stock.Read', () => {
    expect(visibleNavItems({ permissions: ['Stock.Read'] }).map((i) => i.label)).toContain('Talep');
    expect(visibleNavItems({ permissions: ['Catalog.Read'] }).map((i) => i.label)).not.toContain('Talep');
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: SessionService, useValue: { currentUser: () => ({ permissions: ['Catalog.Read'] }) } }] });
    const r = TestBed.runInInjectionContext(() => permissionGuard('Stock.Read')({} as never, {} as never));
    expect(TestBed.inject(Router).serializeUrl(r as never)).toBe('/ana');
  });

  it('parses quantities', () => {
    expect(parseQuantityInput('12,5')).toBe('12.500');
    expect(parseQuantityInput('0')).toBeNull();
    expect(parseQuantityInput('-1')).toBeNull();
    expect(parseQuantityInput('1.2345')).toBeNull();
    expect(parseQuantityInput('1.000')).toBeNull(); // ambiguous dot
    expect(parseQuantityInput('1,5')).toBe('1.500');
    expect(parseQuantityInput('1000')).toBe('1000.000');
    for (const q of ['1000.000', '12.500', '1.000', '999999999.999']) expect(parseQuantityInput(toInput(q))).toBe(q);
    expect(deltaText('15.000', '10.000')).toBe('+5');
    expect(deltaText('7.500', '10.000')).toBe('-2,5');
  });
});
