import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, InvalidResponseError, NetworkError } from '@yapi/shared-client';
import { ConnectivityService } from '../core/connectivity';
import { of } from 'rxjs';
import { permissionGuard } from '../core/permission.guard';
import { SessionService } from '../core/session.service';
import { visibleNavItems } from '../shell/nav-items';
import { PENDING_KV, PENDING_RECEIVE_TTL_MS, PendingReceive, PendingReceiveStore } from './pending-receive';
import { ReceiveListComponent } from './receive-list';
import { ReceiveComponent } from './receive';

// Fakes only (mocked ApiClient, in-memory fake of the Preferences kv): NOT device/simulator verification.
const ship = (over: Record<string, unknown> = {}) => ({
  shipmentId: 5, replenishmentRequestId: 7, variantId: 42, sku: 'S', productFamilyName: 'Vida', status: 'IN_TRANSIT', quantity: '10.000',
  unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false }, shippedAt: '2026-11-19T08:00:00Z', shippedBy: { userId: 'w', displayName: 'Depocu' },
  receivedQuantity: null, discrepancyQuantity: null, receivedAt: null, receivedBy: null, ...over,
});
const done = (q: string, by = 'u1', status = 'RECEIVED', extra: Record<string, unknown> = {}) =>
  ship({ status, receivedQuantity: q, receivedBy: { userId: by, displayName: 'X' }, ...extra });
const ok = (value: unknown, etag = '"e1"') => ({ value, etag });
const err = (status: number, code = 'X') => new ApiError(status, { code } as never);
const KEY = 'yapi.pendingReceive.v1';
const rec = (over: Partial<PendingReceive> = {}): PendingReceive => ({ v: 1, userId: 'u1', shipmentId: 5, key: 'k-old', receivedQuantity: '8.000', ifMatch: '"e0"', createdAt: Date.now(), ...over });
const mem = new Map<string, string>();
const gate: { set: Promise<void> | null; fail: boolean } = { set: null, fail: false };
const fakeKv = {
  get: async (k: string) => mem.get(k) ?? null,
  set: async (k: string, v: string) => {
    if (gate.set) await gate.set;
    if (gate.fail) throw new Error('disk full');
    mem.set(k, v);
  },
};
const kvProvider = { provide: PENDING_KV, useValue: fakeKv };
const stored = (): PendingReceive[] => JSON.parse(mem.get(KEY) ?? '[]');
const seed = (r: unknown[]) => mem.set(KEY, JSON.stringify(r));

async function setup(api: Record<string, unknown>, opts: { permissions?: string[]; userId?: string } = {}) {
  const expire = vi.fn();
  TestBed.configureTestingModule({
    imports: [ReceiveComponent],
    providers: [
      provideRouter([]),
      kvProvider,
      { provide: ApiClient, useValue: { getReplenishmentShipment: vi.fn().mockResolvedValue(ok(ship())), ...api } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: opts.userId ?? 'u1', permissions: opts.permissions ?? ['Replenishment.Receive'] }), expire } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id: '5' })) } },
    ],
  });
  const f = TestBed.createComponent(ReceiveComponent);
  const el = f.nativeElement as HTMLElement;
  const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
  await settle();
  const type = async (v: string) => { const i = el.querySelector('#qty') as HTMLInputElement; i.value = v; i.dispatchEvent(new Event('input')); await settle(); };
  const all = () => [...el.querySelectorAll('button')];
  const btn = (label: string) => (all().find((b) => b.textContent?.trim() === label) ?? all().find((b) => b.textContent?.includes(label))) as HTMLButtonElement | undefined;
  const click = async (label: string) => { btn(label)!.click(); await settle(); };
  return { el, settle, type, click, btn, expire, f };
}

beforeEach(() => { mem.clear(); gate.set = null; gate.fail = false; });

describe('M06 receive', () => {
  it('writes the record before the call, with key, body and If-Match', async () => {
    let seen: PendingReceive[] = [];
    const receive = vi.fn().mockImplementation(() => { seen = stored(); return Promise.resolve(ok(done('8.000', 'u1', 'DISCREPANCY', { discrepancyQuantity: '2.000' }), '"e2"')); });
    const { type, click } = await setup({ receive: undefined, receiveReplenishmentShipment: receive });
    await type('8');
    await click('Eksik teslim al 8');
    expect(seen).toHaveLength(1);
    expect(seen[0]).toMatchObject({ v: 1, userId: 'u1', shipmentId: 5, receivedQuantity: '8.000', ifMatch: '"e1"' });
    expect(receive).toHaveBeenCalledWith(5, '8.000', '"e1"', seen[0].key);
  });

  it.each([
    ['timeout', () => new NetworkError(null, true)],
    ['network', () => new NetworkError('x')],
  ])('no connection (%s) cancels: record deleted, form unlocked, never resent', async (_n, make) => {
    const receive = vi.fn().mockRejectedValue(make());
    const { type, click, el } = await setup({ receiveReplenishmentShipment: receive });
    await type('10');
    await click('Tamamını teslim al');
    expect(stored()).toHaveLength(0);
    expect(el.textContent).toContain('Sunucuya ulaşılamadı; teslim alma iptal edildi');
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
    expect(el.querySelector('#qty')).not.toBeNull();
    expect(receive).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['503', () => err(503)],
    ['500', () => err(500)],
    ['invalid response', () => new InvalidResponseError(200)],
  ])('unknown outcome (%s): resend uses same key, body and If-Match; record deleted on 200', async (_n, make) => {
    const receive = vi.fn().mockRejectedValueOnce(make()).mockResolvedValue(ok(done('10.000')));
    const { type, click, el } = await setup({ receiveReplenishmentShipment: receive });
    await type('10');
    await click('Tamamını teslim al');
    expect(el.textContent).toContain('Sonucu bilinmiyor');
    expect(stored()).toHaveLength(1);
    expect((el.querySelector('#qty'))).toBeNull(); // locked: no field
    await click('Tekrar dene');
    expect(receive).toHaveBeenCalledTimes(2);
    expect(receive.mock.calls[1]).toEqual(receive.mock.calls[0]);
    expect(stored()).toHaveLength(0);
    expect(el.textContent).toContain('10 / 10 teslim alındı');
  });

  it('while the server is unreachable the submit is disabled and sends nothing; it reopens when online', async () => {
    const receive = vi.fn().mockResolvedValue(ok(done('10.000')));
    const { type, click, btn, settle } = await setup({ receiveReplenishmentShipment: receive });
    await type('10');
    const conn = TestBed.inject(ConnectivityService);
    const inner = vi.fn().mockRejectedValueOnce(new TypeError('x')).mockResolvedValue(new Response(null, { status: 200 }));
    const f = conn.wrapFetch('', inner);
    await f('x').catch(() => undefined);
    await settle();
    expect(btn('Tamamını teslim al')!.disabled).toBe(true);
    await click('Tamamını teslim al');
    expect(receive).not.toHaveBeenCalled();
    await f('x');
    await settle();
    expect(btn('Tamamını teslim al')!.disabled).toBe(false);
  });

  it.each([[400, 'VALIDATION_FAILED'], [403, 'FORBIDDEN'], [404, 'NOT_FOUND'], [409, 'OTHER_CONFLICT'], [415, 'X'], [428, 'PRECONDITION_REQUIRED']])('record deleted on %s', async (status, code) => {
    const receive = vi.fn().mockRejectedValue(err(status, code));
    const { type, click, el } = await setup({ receiveReplenishmentShipment: receive });
    await type('9');
    await click('Eksik teslim al');
    expect(stored()).toHaveLength(0);
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
  });

  it('a11y: readout is described by its unit; the result title is a focused heading', async () => {
    const { el, click } = await setup({ receiveReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('10.000'))) });
    expect(el.querySelector('#qty')!.getAttribute('aria-describedby')).toContain('qty-unit');
    expect(el.querySelector('#qty-unit')!.textContent).toBe('Adet');
    await click('Tamamını teslim al');
    const h = el.querySelector('h1[tabindex="-1"]') as HTMLElement;
    expect(h).not.toBeNull();
    expect(document.activeElement).toBe(h);
  });

  it('record deleted on 200', async () => {
    const { click } = await setup({ receiveReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('10.000'))) });
    
    await click('Tamamını teslim al');
    expect(stored()).toHaveLength(0);
  });

  it('double tap sends one call', async () => {
    let resolve!: (v: unknown) => void;
    const receive = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const { btn, settle, click } = await setup({ receiveReplenishmentShipment: receive });
    
    const b = btn('Tamamını teslim al')!;
    b.click(); b.click();
    await settle();
    expect(receive).toHaveBeenCalledTimes(1);
    resolve(ok(done('10.000')));
  });

  it('restart: same user is offered a resend with the stored key', async () => {
    seed([rec()]);
    const receive = vi.fn().mockResolvedValue(ok(done('8.000', 'u1', 'DISCREPANCY', { discrepancyQuantity: '2.000' })));
    const { el, click } = await setup({ receiveReplenishmentShipment: receive });
    expect(el.textContent).toContain('Sonucu bilinmiyor');
    await click('Tekrar dene');
    expect(receive).toHaveBeenCalledWith(5, '8.000', '"e0"', 'k-old');
  });

  it('restart: other user gets none, expired record is purged', async () => {
    seed([rec({ userId: 'someone-else' }), rec({ shipmentId: 6, createdAt: Date.now() - PENDING_RECEIVE_TTL_MS - 1 })]);
    const { el } = await setup({ receiveReplenishmentShipment: vi.fn() });
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
    expect(el.querySelector('#qty')).not.toBeNull();
    expect(stored().map((r) => r.userId + r.shipmentId)).toEqual(['someone-else5']);
  });

  it('restart with a record and shipment already RECEIVED by me with the same quantity shows success', async () => {
    seed([rec()]);
    const { el } = await setup({ getReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('8.000', 'u1', 'DISCREPANCY', { discrepancyQuantity: '2.000' }))) });
    expect(el.textContent).toContain('8 / 10 teslim alındı');
    expect(stored()).toHaveLength(0);
  });

  it('STALE after unknown: received by me with same quantity is success, by another user is a message', async () => {
    for (const [by, qty, expected] of [['u1', '10.000', '10 / 10 teslim alındı'], ['u2', '10.000', 'başka bir kullanıcı'], ['u1', '9.000', 'başka bir kullanıcı']] as const) {
      TestBed.resetTestingModule();
      mem.clear();
      const get = vi.fn().mockResolvedValueOnce(ok(ship())).mockResolvedValue(ok(done(qty, by, qty === '10.000' ? 'RECEIVED' : 'DISCREPANCY')));
      const receive = vi.fn().mockRejectedValueOnce(err(503)).mockRejectedValueOnce(err(409, 'STALE_VERSION'));
      const { type, click, el } = await setup({ getReplenishmentShipment: get, receiveReplenishmentShipment: receive });
      await type('10');
      await click('Tamamını teslim al');
      await click('Tekrar dene');
      expect(el.textContent).toContain(expected);
      expect(stored()).toHaveLength(0);
    }
  });

  it('INVALID_STATE_TRANSITION reloads the shipment', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(ship())).mockResolvedValue(ok(done('10.000', 'u2')));
    const { click, el } = await setup({ getReplenishmentShipment: get, receiveReplenishmentShipment: vi.fn().mockRejectedValue(err(409, 'INVALID_STATE_TRANSITION')) });
    
    await click('Tamamını teslim al');
    expect(get).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('başka bir kullanıcı');
    expect(stored()).toHaveLength(0);
  });

  it('STALE while still IN_TRANSIT reloads the ETag for a new confirm', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(ship())).mockResolvedValue(ok(ship(), '"e9"'));
    const receive = vi.fn().mockRejectedValueOnce(err(409, 'STALE_VERSION')).mockResolvedValue(ok(done('10.000')));
    const { click } = await setup({ getReplenishmentShipment: get, receiveReplenishmentShipment: receive });
    
    await click('Tamamını teslim al');
    
    await click('Tamamını teslim al');
    expect(receive.mock.calls[1][2]).toBe('"e9"');
    expect(receive.mock.calls[1][3]).not.toBe(receive.mock.calls[0][3]);
  });

  it('exceeding shipped and fractions on integer units are blocked client-side', async () => {
    const receive = vi.fn();
    const { type, btn, el, settle } = await setup({ receiveReplenishmentShipment: receive });
    await type('11');
    expect(el.textContent).toContain('fazla teslim alınamaz');
    expect(btn('Tamamını teslim al')!.disabled).toBe(true);
    btn('Tamamını teslim al')!.click(); await settle();
    await type('2,5');
    expect(el.textContent).toContain('ondalık miktar girilemez');
    expect(btn('Tamamını teslim al')!.disabled).toBe(true);
    await type('1.000');
    expect(btn('Tamamını teslim al')!.disabled).toBe(true);
    expect(receive).not.toHaveBeenCalled();
    expect(stored()).toHaveLength(0);
  });

  it.each([['QUANTITY_EXCEEDS_SHIPPED', 'fazla teslim alınamaz'], ['FRACTION_NOT_ALLOWED', 'ondalık miktar girilemez']])('server %s shows a field error', async (code, text) => {
    const { type, click, el } = await setup({ receiveReplenishmentShipment: vi.fn().mockRejectedValue(err(400, code)) });
    await type('9');
    await click('Eksik teslim al');
    expect(el.querySelector('#qty-err')?.textContent).toContain(text);
    expect(stored()).toHaveLength(0);
  });

  it('zero needs a confirm step and sends 0.000 only after it', async () => {
    const receive = vi.fn().mockResolvedValue(ok(done('0.000', 'u1', 'DISCREPANCY', { discrepancyQuantity: '10.000' })));
    const { type, click, el } = await setup({ receiveReplenishmentShipment: receive });
    await type('0');
    await click('Eksik teslim al 0');
    expect(receive).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Hiç teslim almadığınızı');
    await click('Evet, 0 teslim al');
    expect(receive).toHaveBeenCalledWith(5, '0.000', '"e1"', expect.any(String));
  });

  it('result comes from the response, not from the typed value', async () => {
    const { type, click, el } = await setup({ receiveReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('7.000', 'u1', 'DISCREPANCY', { discrepancyQuantity: '3.000' }))) });
    await type('8');
    await click('Eksik teslim al');
    expect(el.textContent).toContain('7 / 10 teslim alındı');
    expect(el.textContent).toContain('yönetici bekliyor');
    expect(el.textContent).not.toContain('8 / 10');
  });

  it('401 mid-write keeps the record and expires the session', async () => {
    const { click, el, expire } = await setup({ receiveReplenishmentShipment: vi.fn().mockRejectedValue(err(401)) });
    
    await click('Tamamını teslim al');
    expect(stored()).toHaveLength(1);
    expect(expire).toHaveBeenCalled();
    expect(el.textContent).toContain('Sonucu bilinmiyor');
  });

  it('check-status with IN_TRANSIT keeps the record and lock; resend uses the same key; Vazgeç needs a confirm', async () => {
    const receive = vi.fn().mockRejectedValueOnce(err(503)).mockResolvedValue(ok(done('10.000')));
    const { click, el } = await setup({ receiveReplenishmentShipment: receive });
    
    await click('Tamamını teslim al');
    await click('Durumu kontrol et');
    expect(stored()).toHaveLength(1);
    expect(el.textContent).toContain('aynı anahtarla güvenle');
    expect(el.querySelector('#qty')).toBeNull();
    await click('Vazgeç');
    expect(stored()).toHaveLength(1);
    await click('Evet, vazgeç');
    expect(stored()).toHaveLength(0);
    expect(el.querySelector('#qty')).not.toBeNull();
    
    await click('Tamamını teslim al');
    expect(receive.mock.calls[1][3]).not.toBe(receive.mock.calls[0][3]);
  });

  it.each([412, 429, 422, 408, 413])('status %s keeps the record locked', async (status) => {
    const { click, el } = await setup({ receiveReplenishmentShipment: vi.fn().mockRejectedValue(err(status)) });
    
    await click('Tamamını teslim al');
    expect(stored()).toHaveLength(1);
    expect(el.textContent).toContain('Tekrar dene');
    expect(el.querySelector('#qty')).toBeNull();
  });

  it('refuses a new confirm while a record exists, without minting a key', async () => {
    const receive = vi.fn();
    const { click, el, btn, settle } = await setup({ receiveReplenishmentShipment: receive });
    
    seed([rec()]); // appears after load (e.g. second tab)
    await click('Tamamını teslim al');
    expect(receive).not.toHaveBeenCalled();
    expect(stored().map((r) => r.key)).toEqual(['k-old']);
    expect(el.textContent).toContain('sonucu bilinmeyen');
    expect(btn('Tekrar dene')).toBeDefined();
    await settle();
  });

  it('a failing record delete after 200 still shows success', async () => {
    const { click, el } = await setup({ receiveReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('10.000'))) });
    
    vi.spyOn(TestBed.inject(PendingReceiveStore), 'remove').mockRejectedValue(new Error('quota'));
    await click('Tamamını teslim al');
    expect(el.textContent).toContain('10 / 10 teslim alındı');
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
  });

  it('Vazgeç keeps the lock and says so when the delete fails', async () => {
    seed([rec()]);
    const { click, el } = await setup({});
    vi.spyOn(TestBed.inject(PendingReceiveStore), 'remove').mockRejectedValue(new Error('io'));
    await click('Vazgeç');
    await click('Evet, vazgeç');
    expect(el.textContent).toContain('Kayıt silinemedi');
    expect(el.querySelector('#qty')).toBeNull();
    expect(stored()).toHaveLength(1);
  });

  it('an :id change during a send ignores that result and loads the new shipment', async () => {
    const { BehaviorSubject } = await import('rxjs');
    const params = new BehaviorSubject(convertToParamMap({ id: '5' }));
    let resolve!: (v: unknown) => void;
    const receive = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const get = vi.fn().mockImplementation(async (id: number) => ok(ship({ shipmentId: id, sku: 'SKU' + id })));
    TestBed.configureTestingModule({ imports: [ReceiveComponent], providers: [provideRouter([]), kvProvider, { provide: ApiClient, useValue: { getReplenishmentShipment: get, receiveReplenishmentShipment: receive } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: ['Replenishment.Receive'] }), expire: vi.fn() } },
      { provide: ActivatedRoute, useValue: { paramMap: params } }] });
    const f = TestBed.createComponent(ReceiveComponent);
    const el = f.nativeElement as HTMLElement;
    const flush = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
    await flush();
    const click = async (l: string) => { const bs = [...el.querySelectorAll('button')]; (bs.find((b) => b.textContent?.trim() === l) ?? bs.find((b) => b.textContent?.includes(l)))!.click(); await flush(); };
    
    await click('Tamamını teslim al');
    params.next(convertToParamMap({ id: '6' }));
    await flush();
    resolve(ok(done('10.000')));
    await flush();
    await flush();
    expect(el.textContent).not.toContain('teslim alındı');
    expect(el.textContent).toContain('SKU: SKU6');
    expect(el.querySelector('#qty')).not.toBeNull();
    expect(stored()).toHaveLength(0);
  });

  it('a slow write holds the POST back until the record is saved; a double tap still sends one call', async () => {
    let release!: () => void;
    gate.set = new Promise<void>((r) => (release = r));
    const receive = vi.fn().mockResolvedValue(ok(done('10.000')));
    const { btn, click, settle } = await setup({ receiveReplenishmentShipment: receive });
    gate.set = null; // loading done; now slow only the record write
    
    gate.set = new Promise<void>((r) => (release = r));
    const b = btn('Tamamını teslim al')!;
    b.click(); b.click();
    await settle();
    expect(receive).not.toHaveBeenCalled();
    expect(stored()).toHaveLength(0);
    release();
    await settle();
    await settle();
    expect(receive).toHaveBeenCalledTimes(1);
  });

  it('a failed write never sends the POST', async () => {
    const receive = vi.fn();
    const { click, el } = await setup({ receiveReplenishmentShipment: receive });
    
    gate.fail = true;
    await click('Tamamını teslim al');
    expect(receive).not.toHaveBeenCalled();
    expect(el.textContent).toContain('gönderilmedi');
    expect(el.querySelector('#qty')).not.toBeNull();
  });

  it('field starts pre-filled with the shipped quantity; clearing it disables the primary button', async () => {
    const { el, btn, type } = await setup({});
    expect((el.querySelector('#qty') as HTMLInputElement).value).toBe('10');
    expect(btn('Tamamını teslim al')!.disabled).toBe(false);
    expect(el.textContent).not.toContain('Tamamı 10');
    await type('');
    expect(btn('Tamamını teslim al')!.disabled).toBe(true);
  });

  it('a changed :id resets unknown state, result and notice', async () => {
    const params = new (await import('rxjs')).BehaviorSubject(convertToParamMap({ id: '5' }));
    seed([rec()]);
    const get = vi.fn().mockResolvedValue(ok(ship()));
    TestBed.configureTestingModule({ imports: [ReceiveComponent], providers: [provideRouter([]), kvProvider, { provide: ApiClient, useValue: { getReplenishmentShipment: get } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: ['Replenishment.Receive'] }), expire: vi.fn() } },
      { provide: ActivatedRoute, useValue: { paramMap: params } }] });
    const f = TestBed.createComponent(ReceiveComponent);
    const flush = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
    await flush();
    const el = f.nativeElement as HTMLElement;
    expect(el.textContent).toContain('Sonucu bilinmiyor');
    params.next(convertToParamMap({ id: '6' }));
    await flush();
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
    expect(el.querySelector('#qty')).not.toBeNull();
  });

  it('403 on load shows an error with a way home; no write permission hides the form', async () => {
    const a = await setup({ getReplenishmentShipment: vi.fn().mockRejectedValue(err(403, 'FORBIDDEN')) });
    expect(a.el.textContent).toContain('yetkiniz yok');
    expect(a.el.textContent).toContain('Ana sayfaya dön');
    TestBed.resetTestingModule();
    const b = await setup({}, { permissions: ['Stock.Read'] });
    expect(b.el.querySelector('#qty')).toBeNull();
  });

  it('dock item and guard need Replenishment.Receive', () => {
    expect(visibleNavItems({ permissions: ['Replenishment.Receive'] }).map((i) => i.label)).toContain('Teslim');
    expect(visibleNavItems({ permissions: ['Stock.Read'] }).map((i) => i.label)).not.toContain('Teslim');
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: SessionService, useValue: { currentUser: () => ({ permissions: ['Stock.Read'] }) } }] });
    const r = TestBed.runInInjectionContext(() => permissionGuard('Replenishment.Receive')({} as never, {} as never));
    expect(TestBed.inject(Router).serializeUrl(r as never)).toBe('/ana');
  });
});

describe('M06 list', () => {
  it('shows IN_TRANSIT cards, empty state, and own unknown-outcome cards', async () => {
    seed([rec({ shipmentId: 9 }), rec({ shipmentId: 8, userId: 'other' })]);
    const list = vi.fn().mockResolvedValue({ items: [ship()], totalCount: 1 });
    TestBed.configureTestingModule({ imports: [ReceiveListComponent], providers: [provideRouter([]), kvProvider, { provide: ApiClient, useValue: { listReplenishmentShipments: list } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: [] }), expire: vi.fn() } }] });
    const f = TestBed.createComponent(ReceiveListComponent);
    await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges();
    const t = (f.nativeElement as HTMLElement).textContent;
    expect(list).toHaveBeenCalledWith({ status: 'IN_TRANSIT', pageSize: 100 });
    expect(t).toContain('Vida');
    expect(t).toContain('Sevkiyat 9: Sonucu bilinmiyor - Tekrar gönder');
    expect(t).not.toContain('Sevkiyat 8');
    expect(await TestBed.inject(PendingReceiveStore).forUser('u1')).toHaveLength(1);
  });

  it('empty list says no pending shipments', async () => {
    TestBed.configureTestingModule({ imports: [ReceiveListComponent], providers: [provideRouter([]), kvProvider, { provide: ApiClient, useValue: { listReplenishmentShipments: vi.fn().mockResolvedValue({ items: [], totalCount: 0 }) } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: [] }), expire: vi.fn() } }] });
    const f = TestBed.createComponent(ReceiveListComponent);
    await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges();
    expect((f.nativeElement as HTMLElement).textContent).toContain('Bekleyen sevkiyat yok');
  });
});

describe('M06 "Sıradaki teslimat" (client-only continuation)', () => {
  const queue = [{ shipmentId: 6, name: 'Boya 2.5L', sku: 'B25' }, { shipmentId: 7, name: 'Kum', sku: 'K' }];

  it('result shows the next shipment name and opens it with the rest of the queue as router state', async () => {
    const nav = vi.spyOn(Router.prototype, 'getCurrentNavigation').mockReturnValue({ extras: { state: { queue: [{ shipmentId: 5, name: 'Self', sku: 'S' }, ...queue] } } } as never);
    const go = vi.spyOn(Router.prototype, 'navigate').mockResolvedValue(true);
    const { click, el } = await setup({ receiveReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('10.000'))) });
    
    await click('Tamamını teslim al');
    expect(el.textContent).toContain('10 / 10 teslim alındı');
    expect(el.querySelector('.next')?.textContent).toContain('Boya 2.5L');
    expect(el.textContent).not.toContain('Self'); // the current shipment is never its own next
    await click('Sıradaki teslimat');
    expect(go).toHaveBeenCalledWith(['/teslim-al', 6], { state: { queue: [queue[1]] } });
    nav.mockRestore();
    go.mockRestore();
  });

  it('without a queue (deep link) the result offers the list instead; malformed state is ignored', async () => {
    const nav = vi.spyOn(Router.prototype, 'getCurrentNavigation').mockReturnValue({ extras: { state: { queue: [{ shipmentId: 'x' }, null] } } } as never);
    const { click, el } = await setup({ receiveReplenishmentShipment: vi.fn().mockResolvedValue(ok(done('10.000'))) });
    
    await click('Tamamını teslim al');
    expect(el.textContent).not.toContain('Sıradaki');
    expect(el.querySelector('a.act')?.getAttribute('href')).toBe('/teslim-al');
    nav.mockRestore();
  });

  it('list rows pass the rows after the tapped one, then the ones before, as the queue', async () => {
    const list = vi.fn().mockResolvedValue({ items: [ship({ shipmentId: 1, sku: 'A' }), ship({ shipmentId: 2, sku: 'B' }), ship({ shipmentId: 3, sku: 'C' })], totalCount: 3 });
    TestBed.configureTestingModule({ imports: [ReceiveListComponent], providers: [provideRouter([]), kvProvider, { provide: ApiClient, useValue: { listReplenishmentShipments: list } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: [] }), expire: vi.fn() } }] });
    const go = vi.spyOn(Router.prototype, 'navigateByUrl').mockResolvedValue(true);
    const f = TestBed.createComponent(ReceiveListComponent);
    await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges();
    ((f.nativeElement as HTMLElement).querySelectorAll('a.row')[1] as HTMLAnchorElement).click();
    expect(go.mock.calls[0][1]).toMatchObject({ state: { queue: [{ shipmentId: 3, name: 'Vida', sku: 'C' }, { shipmentId: 1, name: 'Vida', sku: 'A' }] } });
    go.mockRestore();
  });
});
