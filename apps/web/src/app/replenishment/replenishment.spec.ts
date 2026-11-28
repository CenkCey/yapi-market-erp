import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { keyFor, parseReplQuantity, parseShipQuantity, triggerRef } from './repl-common';
import { ReplenishmentDetailComponent } from './repl-detail';
import { ReplenishmentListComponent } from './repl-list';

const problem = (status: number, code: string, errors?: Record<string, string[]>) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...(errors ? { errors } : {}) } as never);
const unit = (frac = false) => ({ unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: frac });
const detail = (over: Record<string, unknown> = {}) => ({
  replenishmentRequestId: 7001, variantId: 1042, sku: 'SKU-1042', productFamilyName: 'Çivi', unit: unit(), isActive: true, status: 'CREATED',
  quantity: '20.000', initialQuantity: '20.000', triggerType: 'SALE', triggerReferenceId: 55, shelfQuantityAtTrigger: '4.000', shelfMinimumAtTrigger: '10.000',
  createdAt: '2026-11-13T10:15:00Z', cancelledAt: null, cancelledBy: null, cancelReason: null,
  reserved: '0.000', shipped: '0.000', remaining: '20.000', cancelled: '0.000', preparedAt: null, preparedBy: null, shipments: [], mayNoLongerBeNeeded: false,
  events: [{ eventId: 1, type: 'CREATED', oldQuantity: null, newQuantity: '20.000', actor: null, occurredAt: '2026-11-13T10:15:00Z' }], ...over,
});
type C = Record<string, (...a: unknown[]) => unknown>;
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

function configure(permissions: string[], api: Record<string, unknown>, query: Record<string, string> = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      { provide: SessionService, useValue: { currentUser: signal({ userId: 'me', permissions }) } },
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query), paramMap: convertToParamMap({ replenishmentRequestId: '7001' }) } } },
    ],
  });
}
async function mount<T>(type: new () => T) {
  const fixture = TestBed.createComponent(type);
  await fixture.whenStable();
  fixture.detectChanges();
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  return { el: fixture.nativeElement as HTMLElement, c: fixture.componentInstance as unknown as C, flush };
}
const press = async (el: Element, label: string, flush: () => Promise<void>) => {
  [...el.querySelectorAll('button')].find((b) => text(b) === label)!.click();
  await flush();
};
const type = async (el: Element, selector: string, v: string, flush: () => Promise<void>) => {
  const input = el.querySelector<HTMLInputElement>(selector)!;
  input.value = v;
  input.dispatchEvent(new Event('input'));
  await flush();
};

describe('repl-common', () => {
  it('parses new quantities with unit rules', () => {
    expect(parseReplQuantity('30', false).value).toBe('30.000');
    expect(parseReplQuantity('2,5', true).value).toBe('2.500');
    expect(parseReplQuantity('', true).error).toBe('Miktarı yazın.');
    expect(parseReplQuantity('abc', true).error).toBe('Geçerli bir miktar yazın.');
    expect(parseReplQuantity('0', true).error).toBe('Miktar sıfırdan büyük olmalı.');
    expect(parseReplQuantity('1,2345', true).error).toContain('3 ondalık');
    expect(parseReplQuantity('2,5', false).error).toContain('ondalık miktar girilemez');
    expect(parseReplQuantity('1000000000', true).error).toContain('999.999.999,999');
  });
  it('maps trigger references', () => {
    expect(triggerRef('SALE', 5).link).toEqual(['/satis', '5']);
    expect(triggerRef('COUNT_APPROVAL', 6).link).toEqual(['/stok/sayim', '6']);
    expect(triggerRef('OPENING', 7)).toEqual({ text: 'Belge #7', link: null });
    expect(triggerRef('POLICY_CHANGE', null).text).toBe('Belge yok');
  });
});

describe('ReplenishmentListComponent', () => {
  const item = { replenishmentRequestId: 7001, variantId: 1042, sku: 'S', productFamilyName: 'Çivi', unit: unit(), isActive: true, status: 'CREATED', quantity: '20.000', triggerType: 'SALE', createdAt: '2026-11-13T10:15:00Z', cancelledAt: null };
  const page = (items: unknown[]) => ({ items, totalCount: items.length, page: 1, pageSize: 25 });

  it('editor opens on Bekliyor, others on Tümü; no create action', async () => {
    const list = vi.fn().mockResolvedValue(page([item]));
    configure(['Stock.Read', 'Replenishment.Edit'], { listReplenishmentRequests: list });
    const { el } = await mount(ReplenishmentListComponent);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ status: ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'], sort: '-createdAt' }));
    expect(el.textContent).toContain('#7001');
    expect(el.textContent).toContain('Yeni');
    expect(el.querySelector('.head-actions')).toBeNull();

    TestBed.resetTestingModule();
    const other = vi.fn().mockResolvedValue(page([item]));
    configure(['Stock.Read'], { listReplenishmentRequests: other });
    await mount(ReplenishmentListComponent);
    expect(other).toHaveBeenCalledWith(expect.objectContaining({ status: undefined }));
  });

  it('empty default queue offers all requests; deep link and forbidden handled', async () => {
    const list = vi.fn().mockResolvedValue(page([]));
    configure(['Stock.Read', 'Replenishment.Edit'], { listReplenishmentRequests: list });
    const { el, flush } = await mount(ReplenishmentListComponent);
    expect(el.textContent).toContain('Bu filtreyle talep yok');
    await press(el, 'Filtreleri temizle', flush);
    expect(list).toHaveBeenLastCalledWith(expect.objectContaining({ status: undefined }));
    expect(el.textContent).toContain('Henüz ikmal talebi yok');

    TestBed.resetTestingModule();
    const deep = vi.fn().mockResolvedValue(page([item]));
    configure(['Stock.Read'], { listReplenishmentRequests: deep }, { durum: 'CANCELLED' });
    await mount(ReplenishmentListComponent);
    expect(deep).toHaveBeenCalledWith(expect.objectContaining({ status: ['CANCELLED'] }));

    TestBed.resetTestingModule();
    configure(['Stock.Read'], { listReplenishmentRequests: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    const f = await mount(ReplenishmentListComponent);
    expect(f.el.textContent).toContain('Yetkiniz yok');
  });
});

describe('ReplenishmentDetailComponent', () => {
  const versioned = (v: unknown, etag = '"e1"') => ({ value: v, etag });

  it('shows why, system actor, and actions only for editors on CREATED', async () => {
    configure(['Stock.Read', 'Replenishment.Edit'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(detail())) });
    const { el } = await mount(ReplenishmentDetailComponent);
    expect(el.textContent).toContain('Raf stoğu 4 iken, minimum 10 değerinin altına düştü.');
    expect(el.textContent).toContain('Sistem');
    expect(text(el.querySelector('.card-foot'))).toContain('Miktarı değiştir');
    expect(el.querySelector('.card-foot')?.textContent).toContain('Talebi iptal et');

    TestBed.resetTestingModule();
    configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(detail())) });
    const ro = await mount(ReplenishmentDetailComponent);
    expect(ro.el.querySelector('.card-foot')).toBeNull();
    expect(ro.el.textContent).toContain('Depo hazırlığı bekleniyor');

    TestBed.resetTestingModule();
    configure(['Stock.Read', 'Replenishment.Edit'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(detail({ status: 'PREPARING' }))) });
    const locked = await mount(ReplenishmentDetailComponent);
    expect(locked.el.querySelector('.card-foot')).toBeNull();
    expect(locked.el.textContent).toContain('Miktar değiştirilemez');
  });

  it('edit sends the ETag, blocks unchanged value, and applies the response', async () => {
    const change = vi.fn().mockResolvedValue(versioned(detail({ quantity: '30.000', events: [] }), '"e2"'));
    configure(['Stock.Read', 'Replenishment.Edit'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(detail())), changeReplenishmentQuantity: change });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Miktarı değiştir', flush);
    await press(el, 'Kaydet', flush);
    expect(change).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Miktar değişmedi.');
    await type(el, '#q-in', '30', flush);
    await press(el, 'Kaydet', flush);
    expect(change).toHaveBeenCalledWith(7001, '30.000', '"e1"');
    expect(el.querySelector('.modal')).toBeNull();
    expect(el.textContent).toContain('Miktar 30 ADT olarak güncellendi.');
    expect(el.textContent).toContain('Başlangıç: 20 ADT');
  });

  it('cancel requires a reason; STALE_VERSION reloads with a warning; REQUEST_LOCKED removes actions', async () => {
    const get = vi.fn().mockResolvedValue(versioned(detail()));
    const cancel = vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockRejectedValueOnce(problem(409, 'REQUEST_LOCKED'));
    configure(['Stock.Read', 'Replenishment.Edit'], { getReplenishmentRequest: get, cancelReplenishmentRequest: cancel });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Talebi iptal et', flush);
    const modal = () => el.querySelector('.modal')!;
    await press(modal(), 'Talebi iptal et', flush); // dialog confirm, empty reason
    expect(cancel).not.toHaveBeenCalled();
    expect(el.textContent).toContain('İptal nedenini yazın.');
    await type(el, '#r-in', '  Yanlış tetiklendi ', flush);
    await press(modal(),'Talebi iptal et', flush);
    expect(cancel).toHaveBeenCalledWith(7001, 'Yanlış tetiklendi', '"e1"');
    expect(get).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('Talep siz işlem yaparken değişti.');

    get.mockResolvedValue(versioned(detail({ status: 'PREPARING' })));
    await press(el, 'Talebi iptal et', flush);
    await type(el, '#r-in', 'x', flush);
    await press(modal(),'Talebi iptal et', flush);
    expect(el.textContent).toContain('Depo hazırlığı başladı; talep artık değiştirilemez.');
    expect(el.querySelector('.card-foot')).toBeNull();
  });

  it('server field error and 404 are shown', async () => {
    const change = vi.fn().mockRejectedValue(problem(409, 'FRACTION_NOT_ALLOWED'));
    configure(['Stock.Read', 'Replenishment.Edit'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(detail())), changeReplenishmentQuantity: change });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Miktarı değiştir', flush);
    await type(el, '#q-in', '25', flush);
    await press(el, 'Kaydet', flush);
    expect(el.querySelector('.modal')).not.toBeNull();
    expect(text(el.querySelector('#q-err'))).toBe('Bu birimde ondalık miktar girilemez.');

    TestBed.resetTestingModule();
    configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockRejectedValue(problem(404, 'NOT_FOUND')) });
    const nf = await mount(ReplenishmentDetailComponent);
    expect(nf.el.textContent).toContain('Talep bulunamadı.');
  });
});

describe('W09 helpers', () => {
  it('idempotency key is reused only for the same action, etag and body', () => {
    const a = keyFor(null, 'ship', '"e1"', '4.000');
    expect(keyFor(a, 'ship', '"e1"', '4.000').key).toBe(a.key);
    expect(keyFor(a, 'ship', '"e1"', '5.000').key).not.toBe(a.key);
    expect(keyFor(a, 'ship', '"e2"', '4.000').key).not.toBe(a.key);
    expect(keyFor(a, 'hold', '"e1"', '4.000').key).not.toBe(a.key);
  });
  it('ship quantity is limited by reserved', () => {
    expect(parseShipQuantity('4', false, 5000n, 'ADT').value).toBe('4.000');
    expect(parseShipQuantity('6', false, 5000n, 'ADT').error).toBe('En çok 5 ADT sevk edilebilir.');
    expect(parseShipQuantity('1,5', false, 5000n, 'ADT').error).toContain('ondalık miktar girilemez');
  });
});

describe('W09 list', () => {
  const page = (items: unknown[]) => ({ items, totalCount: items.length, page: 1, pageSize: 25 });
  const row = { replenishmentRequestId: 7001, variantId: 1, sku: 'S', productFamilyName: 'Çivi', unit: unit(), isActive: true, status: 'ON_HOLD', quantity: '20.000', triggerType: 'SALE', createdAt: '2020-01-01T00:00:00Z', cancelledAt: null };

  it('Fulfil holder defaults to the queue, oldest first, with Bekleme column', async () => {
    const list = vi.fn().mockResolvedValue(page([row]));
    configure(['Stock.Read', 'Replenishment.Fulfil'], { listReplenishmentRequests: list });
    const { el, flush } = await mount(ReplenishmentListComponent);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ status: ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED'], sort: 'createdAt' }));
    expect(el.querySelector('[aria-label="Görünüm"] [aria-checked="true"]')?.textContent).toBe('Depo kuyruğu');
    expect(el.textContent).toContain('Bekleme');
    expect(el.textContent).toContain('gündür');
    await press(el, 'Tüm talepler', flush);
    expect(list).toHaveBeenLastCalledWith(expect.objectContaining({ status: ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'], sort: '-createdAt' }));
  });

  it('deep link sends repeated statuses; others see no view switch', async () => {
    const list = vi.fn().mockResolvedValue(page([row]));
    const route = { snapshot: { queryParamMap: { getAll: (k: string) => (k === 'durum' ? ['ON_HOLD', 'SHIPPED'] : []), get: (k: string) => (k === 'sirala' ? 'status' : null) }, paramMap: convertToParamMap({}) } };
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: { listReplenishmentRequests: list } }, { provide: SessionService, useValue: { currentUser: signal({ permissions: ['Stock.Read'] }) } }, { provide: ActivatedRoute, useValue: route }] });
    const { el } = await mount(ReplenishmentListComponent);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ status: ['ON_HOLD', 'SHIPPED'], sort: 'status' }));
    expect(el.querySelector('[aria-label="Görünüm"]')).toBeNull();
    expect(el.textContent).toContain('Durum: Beklemede +1');
  });
});

describe('W09 detail', () => {
  const versioned = (v: unknown, etag = '"e1"') => ({ value: v, etag });
  const shipment = { shipmentId: 3001, quantity: '4.000', status: 'IN_TRANSIT', shippedAt: '2026-11-14T10:00:00Z', shippedBy: { userId: 'u', displayName: 'Ali' }, receivedQuantity: null, discrepancyQuantity: null };
  const preparing = (over: Record<string, unknown> = {}) => detail({ status: 'PREPARING', reserved: '8.000', remaining: '20.000', preparedAt: '2026-11-14T09:00:00Z', preparedBy: { userId: 'u', displayName: 'Ali' }, ...over });
  const labels = (el: Element) => [...el.querySelectorAll('.action-bar button')].map((b) => text(b));
  const F = ['Stock.Read', 'Replenishment.Fulfil'];
  const get = (v: unknown) => ({ getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(v)) });

  it('button sets follow status and permission', async () => {
    configure(F, get(detail()));
    expect(labels((await mount(ReplenishmentDetailComponent)).el)).toEqual(['Hazırla']);
    TestBed.resetTestingModule();
    configure(F, get(preparing()));
    expect(labels((await mount(ReplenishmentDetailComponent)).el)).toEqual(['Rezervi tamamla', 'Beklemeye al', 'Sevk et']);
    TestBed.resetTestingModule();
    configure(F, get(preparing({ reserved: '20.000' })));
    expect(labels((await mount(ReplenishmentDetailComponent)).el)).toEqual(['Beklemeye al', 'Sevk et']);
    TestBed.resetTestingModule();
    configure(F, get(preparing({ status: 'ON_HOLD', reserved: '0.000' })));
    expect(labels((await mount(ReplenishmentDetailComponent)).el)).toEqual(['Hazırla']);
    TestBed.resetTestingModule();
    configure(F, get(preparing({ status: 'PARTIALLY_SHIPPED', reserved: '0.000', shipped: '4.000', remaining: '16.000', shipments: [shipment] })));
    const ps = await mount(ReplenishmentDetailComponent);
    expect(labels(ps.el)).toEqual(['Hazırla']);
    expect(ps.el.textContent).toContain('Yoldaki sevkler rafta sayılıp teslim alınınca');
    expect(ps.el.querySelector('#sevk-3001')).not.toBeNull();
    TestBed.resetTestingModule();
    configure(['Stock.Read'], get(preparing()));
    const ro = await mount(ReplenishmentDetailComponent);
    expect(ro.el.querySelector('.action-bar')).toBeNull();
    expect(ro.el.textContent).toContain('Depo hazırlığı');
    TestBed.resetTestingModule();
    configure(F, get(detail({ mayNoLongerBeNeeded: true })));
    expect((await mount(ReplenishmentDetailComponent)).el.textContent).toContain('Bu talep artık gerekmeyebilir');
  });

  it('prepare from CREATED confirms, sends key, and warns when put on hold', async () => {
    const prepare = vi.fn().mockResolvedValue(versioned(preparing({ status: 'ON_HOLD', reserved: '0.000' }), '"e2"'));
    configure(F, { ...get(detail()), prepareReplenishmentRequest: prepare });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Hazırla', flush);
    expect(prepare).not.toHaveBeenCalled();
    await press(el.querySelector('.modal')!, 'Hazırla', flush);
    expect(prepare).toHaveBeenCalledWith(7001, '"e1"', expect.any(String));
    expect(el.querySelector('.modal')).toBeNull();
    expect(el.textContent).toContain('Depoda ayrılabilir stok yok; talep beklemeye alındı.');
  });

  it('prepare outcomes: short reservation warns, no-op says already reserved', async () => {
    const prepare = vi.fn()
      .mockResolvedValueOnce(versioned(preparing({ reserved: '12.000' }), '"e2"'))
      .mockResolvedValueOnce(versioned(preparing({ reserved: '12.000' }), '"e2"'));
    configure(F, { ...get(preparing()), prepareReplenishmentRequest: prepare });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Rezervi tamamla', flush);
    expect(el.textContent).toContain('12 ADT ayrıldı. İstenen miktarın tamamı için depo stoğu yetmedi.');
    expect(el.textContent).toContain('henüz ayrılmadı');
    await press(el, 'Rezervi tamamla', flush);
    expect(el.textContent).toContain('Tamamı zaten ayrılmış.');
  });

  it('prepare with nothing available shows INSUFFICIENT_STOCK with a stock link', async () => {
    const prepare = vi.fn().mockRejectedValue(problem(409, 'INSUFFICIENT_STOCK'));
    configure(F, { ...get(preparing({ status: 'ON_HOLD', reserved: '0.000' })), prepareReplenishmentRequest: prepare });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Hazırla', flush);
    expect(text(el.querySelector('.repl-fulfil .alert'))).toContain('Depoda ayrılabilecek stok yok.');
    expect(el.querySelector('.repl-fulfil .alert a')?.textContent).toContain('Varyant stoğunu gör');
    expect(labels(el)).toEqual(['Hazırla']);
  });

  it('hold needs a reason; network failure keeps the key, body change regenerates it', async () => {
    const hold = vi.fn().mockRejectedValueOnce(new NetworkError(new TypeError('net'))).mockRejectedValueOnce(new NetworkError(new TypeError('net'))).mockResolvedValue(versioned(preparing({ status: 'ON_HOLD', reserved: '0.000' }), '"e2"'));
    configure(F, { ...get(preparing()), holdReplenishmentRequest: hold });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Beklemeye al', flush);
    const modal = () => el.querySelector('.modal')!;
    await press(modal(), 'Beklemeye al', flush);
    expect(hold).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Bekleme nedenini yazın.');
    await type(el, '#r-in', ' Sayım ', flush);
    await press(modal(), 'Beklemeye al', flush);
    expect(el.textContent).toContain('Bağlantı koptu. İşlemin kaydedilip kaydedilmediği belli değil');
    await press(modal(), 'Beklemeye al', flush);
    await type(el, '#r-in', 'Başka neden', flush);
    await press(modal(), 'Beklemeye al', flush);
    const keys = hold.mock.calls.map((c) => c[3]);
    expect(hold.mock.calls[0][1]).toBe('Sayım');
    expect(keys[0]).toBe(keys[1]);
    expect(keys[2]).not.toBe(keys[1]);
    expect(el.querySelector('.modal')).toBeNull();
  });

  it('ship: prefilled with reserved, max precheck, consequence line, success flash', async () => {
    const after = preparing({ status: 'PARTIALLY_SHIPPED', reserved: '4.000', shipped: '4.000', remaining: '16.000', shipments: [shipment] });
    const ship = vi.fn().mockResolvedValue(versioned(after, '"e2"'));
    configure(F, { ...get(preparing()), createReplenishmentShipment: ship });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Sevk et', flush);
    expect(el.querySelector<HTMLInputElement>('#q-in')!.value).toBe('8');
    expect(el.querySelector('#q-cons')?.textContent).toContain('12 ADT için yeni rezerv gerekecek.');
    await type(el, '#q-in', '9', flush);
    await press(el.querySelector('.modal')!, 'Sevk et', flush);
    expect(ship).not.toHaveBeenCalled();
    expect(text(el.querySelector('#q-err'))).toBe('En çok 8 ADT sevk edilebilir.');
    await type(el, '#q-in', '4', flush);
    expect(el.querySelector('#q-cons')?.textContent).toContain('4 ADT rezerv saklanır; 16 ADT kalır.');
    await press(el.querySelector('.modal')!, 'Sevk et', flush);
    expect(ship).toHaveBeenCalledWith(7001, '4.000', '"e1"', expect.any(String));
    expect(el.textContent).toContain('4 ADT sevk edildi. Sevk #3001.');
  });

  it.each([
    ['QUANTITY_EXCEEDS_RESERVED', 'En çok 8 ADT sevk edilebilir.'],
    ['FRACTION_NOT_ALLOWED', 'Bu birimde ondalık miktar girilemez.'],
  ])('ship %s stays open with a field error', async (code, msg) => {
    configure(F, { ...get(preparing()), createReplenishmentShipment: vi.fn().mockRejectedValue(problem(409, code)) });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Sevk et', flush);
    await press(el.querySelector('.modal')!, 'Sevk et', flush);
    expect(el.querySelector('.modal')).not.toBeNull();
    expect(text(el.querySelector('#q-err'))).toBe(msg);
  });

  it('ship errors: key reuse, busy keeps key, stale reloads, closed state', async () => {
    const g = vi.fn().mockResolvedValue(versioned(preparing()));
    const ship = vi.fn()
      .mockRejectedValueOnce(problem(409, 'IDEMPOTENCY_KEY_REUSED'))
      .mockRejectedValueOnce(problem(503, 'SERVICE_BUSY'))
      .mockRejectedValueOnce(problem(409, 'STALE_VERSION'))
      .mockRejectedValueOnce(problem(409, 'INVALID_STATE_TRANSITION'));
    configure(F, { getReplenishmentRequest: g, createReplenishmentShipment: ship });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    const go = async () => { await press(el, 'Sevk et', flush); await press(el.querySelector('.modal')!, 'Sevk et', flush); };
    await go();
    expect(el.textContent).toContain('İstek yenilenemedi, bir kez daha deneyin.');
    await press(el.querySelector('.modal')!, 'Sevk et', flush);
    expect(el.textContent).toContain('Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.');
    expect(ship.mock.calls[1][3]).not.toBe(ship.mock.calls[0][3]);
    await press(el.querySelector('.modal')!, 'Sevk et', flush);
    expect(ship.mock.calls[2][3]).toBe(ship.mock.calls[1][3]);
    expect(el.querySelector('.modal')).toBeNull();
    expect(el.textContent).toContain('Talep siz işlem yaparken değişti.');
    g.mockResolvedValue(versioned(preparing({ status: 'COMPLETED' })));
    await go();
    expect(el.textContent).toContain('Bu talep zaten kapanmış: Tamamlandı.');
  });

  it('forbidden hides the actions', async () => {
    configure(F, { ...get(preparing({ status: 'ON_HOLD', reserved: '0.000' })), prepareReplenishmentRequest: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    await press(el, 'Hazırla', flush);
    expect(el.textContent).toContain('Bu işlem için yetkiniz yok.');
    expect(el.querySelector('.action-bar')).toBeNull();
  });

  it('renders new timeline events', async () => {
    const ev = (eventId: number, type: string, o: Record<string, unknown>) => ({ eventId, type, oldQuantity: null, newQuantity: null, actor: null, occurredAt: '2026-11-14T09:00:00Z', reason: null, shipmentId: null, ...o });
    configure(['Stock.Read'], get(preparing({ status: 'ON_HOLD', events: [
      ev(2, 'PREPARATION_STARTED', { newQuantity: '8.000' }), ev(3, 'RESERVATION_CHANGED', { oldQuantity: '8.000', newQuantity: '0.000' }),
      ev(4, 'PUT_ON_HOLD', { reason: 'Sayım' }), ev(5, 'SHIPPED', { newQuantity: '4.000', shipmentId: 3001 }),
    ] })));
    const { el } = await mount(ReplenishmentDetailComponent);
    const t = text(el.querySelector('.timeline'));
    expect(t).toContain('Hazırlık başladı');
    expect(t).toContain('8 ADT ayrıldı');
    expect(t).toContain('8 → 0 ADT');
    expect(t).toContain('Neden: Sayım');
    expect(t).toContain('4 ADT · Sevk #3001');
  });
});
