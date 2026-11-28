import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { permissionGuard } from '../core/permission.guard';
import { SessionService } from '../core/session.service';
import { visibleNavItems } from '../shell/nav-items';
import { PENDING_KV, PENDING_RECEIVE_TTL_MS } from '../receive/pending-receive';
import { CountComponent } from './count';
import { CountListComponent } from './count-list';
import { PendingCount, PendingCountStore } from './pending-count';

// Fakes only (mocked ApiClient, in-memory fake of the Preferences kv): NOT device/simulator verification.
const variant = (over: Record<string, unknown> = {}) => ({
  variantId: 42, sku: 'S1', isActive: true, unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 1, name: 'Vida' },
  stock: { shelf: { onHand: '10.000', reserved: '0.000', available: '10.000' }, warehouse: { onHand: '99.000', reserved: '0.000', available: '99.000' } }, ...over,
});
const stockCount = (over: Record<string, unknown> = {}) => ({
  stockCountId: 8001, status: 'SUBMITTED', createdAt: new Date().toISOString(), createdBy: { userId: 'u1', displayName: 'X' }, closedAt: null, closedBy: null,
  lines: [{ lineId: 1, variantId: 42, sku: 'S1', productFamilyName: 'Vida', unit: { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false }, isActive: true, location: 'SHELF_AREA', systemQuantity: '10.000', countedQuantity: '7.000', reason: 'COUNT', note: null }],
  ...over,
});
const created = { value: stockCount(), etag: '"c1"', location: '/x' };
const err = (status: number, code = 'X') => new ApiError(status, { code } as never);
const KEY = 'yapi.pendingCount.v1';
const rec = (over: Partial<PendingCount> = {}): PendingCount => ({ v: 1, userId: 'u1', key: 'k-old', sku: 'S1', createdAt: Date.now(), line: { variantId: 42, location: 'SHELF_AREA', countedQuantity: '7.000', reason: 'COUNT' }, ...over });
const mem = new Map<string, string>();
const fakeKv = { get: async (k: string) => mem.get(k) ?? null, set: async (k: string, v: string) => void mem.set(k, v) };
const stored = (): PendingCount[] => JSON.parse(mem.get(KEY) ?? '[]');
const seed = (r: unknown[]) => mem.set(KEY, JSON.stringify(r));
const PERMS = ['Stock.Count.Shelf'];

async function setup(api: Record<string, unknown>, opts: { permissions?: string[] } = {}) {
  TestBed.configureTestingModule({
    imports: [CountComponent],
    providers: [
      provideRouter([]),
      { provide: PENDING_KV, useValue: fakeKv },
      { provide: ApiClient, useValue: { getVariant: vi.fn().mockResolvedValue(variant()), ...api } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: opts.permissions ?? PERMS }), expire: vi.fn() } },
    ],
  });
  const f = TestBed.createComponent(CountComponent);
  const el = f.nativeElement as HTMLElement;
  const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
  await settle();
  const typeIn = async (id: string, v: string) => { const i = el.querySelector(id) as HTMLInputElement; i.value = v; i.dispatchEvent(new Event('input')); await settle(); };
  const all = () => [...el.querySelectorAll('button')];
  const btn = (label: string) => (all().find((b) => b.textContent?.trim() === label) ?? all().find((b) => b.textContent?.includes(label))) as HTMLButtonElement | undefined;
  const click = async (label: string) => { btn(label)!.click(); await settle(); };
  const load = async (id = '42') => { await typeIn('#vid', id); await click('Getir'); };
  const count = async (q: string) => { await load(); await typeIn('#qty', q); };
  return { el, settle, typeIn, click, btn, load, count, f };
}

beforeEach(() => mem.clear());

describe('M07 count', () => {
  it('shows system quantity before entry and writes the record before the call', async () => {
    let seen: PendingCount[] = [];
    const create = vi.fn().mockImplementation(() => { seen = stored(); return Promise.resolve(created); });
    const { el, count, click } = await setup({ createStockCount: create });
    await count('7');
    expect(el.querySelector('#sys')?.textContent).toContain('Sistemde 10 Adet');
    await click('Sayımı gönder');
    expect(seen).toHaveLength(1);
    expect(seen[0]).toMatchObject({ v: 1, userId: 'u1', line: { variantId: 42, location: 'SHELF_AREA', countedQuantity: '7.000', reason: 'COUNT' } });
    expect(create).toHaveBeenCalledWith([seen[0].line], seen[0].key);
    expect(stored()).toHaveLength(0); // deleted on 2xx
    expect(el.textContent).toContain('Onay bekliyor');
    expect(el.textContent).toContain('Sayım stoğu değiştirmez');
  });

  it.each([
    ['network', () => new NetworkError('x')],
    ['timeout', () => new NetworkError(null, true)],
  ])('no connection (%s) cancels: record deleted, never resent', async (_n, make) => {
    const create = vi.fn().mockRejectedValue(make());
    const { el, count, click } = await setup({ createStockCount: create });
    await count('7');
    await click('Sayımı gönder');
    expect(stored()).toHaveLength(0);
    expect(el.textContent).toContain('Sunucuya ulaşılamadı; sayım iptal edildi');
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
    expect(create).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['503', () => err(503)],
    ['500', () => err(500)],
  ])('unknown outcome (%s): resend uses same key and body; deleted on 2xx', async (_n, make) => {
    const create = vi.fn().mockRejectedValueOnce(make()).mockResolvedValue(created);
    const { el, count, click } = await setup({ createStockCount: create });
    await count('7');
    await click('Sayımı gönder');
    expect(el.textContent).toContain('Sonucu bilinmiyor');
    expect(stored()).toHaveLength(1);
    await click('Tekrar dene');
    expect(create).toHaveBeenCalledTimes(2);
    expect(create.mock.calls[1]).toEqual(create.mock.calls[0]);
    expect(stored()).toHaveLength(0);
    expect(el.textContent).toContain('Onay bekliyor');
  });

  it.each([[400, 'VALIDATION_FAILED'], [403, 'FORBIDDEN'], [409, 'COUNT_PENDING'], [415, 'X']])('record deleted on definite %s', async (status, code) => {
    const { el, count, click } = await setup({ createStockCount: vi.fn().mockRejectedValue(err(status, code)) });
    await count('7');
    await click('Sayımı gönder');
    expect(stored()).toHaveLength(0);
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
  });

  it('a11y: readout is described by its unit; the result title is a focused heading', async () => {
    const { el, count, click } = await setup({ createStockCount: vi.fn().mockResolvedValue(created) });
    await count('7');
    expect(el.querySelector('#qty')!.getAttribute('aria-describedby')).toContain('qty-unit');
    await click('Sayımı gönder');
    const h = el.querySelector('h2[tabindex="-1"]') as HTMLElement;
    expect(h.textContent).toContain('Sayım gönderildi');
    expect(document.activeElement).toBe(h);
  });

  it('WAREHOUSE as shelf user: server 403 is shown', async () => {
    const create = vi.fn().mockRejectedValue(err(403, 'FORBIDDEN'));
    const { el, count, click } = await setup({ createStockCount: create }, { permissions: ['Stock.Count.Shelf', 'Stock.Count.Warehouse'] });
    await click('Depo');
    await count('7');
    expect(el.querySelector('#sys')?.textContent).toContain('Sistemde 99');
    await click('Sayımı gönder');
    expect(create.mock.calls[0][0][0].location).toBe('WAREHOUSE');
    expect(el.textContent).toContain('Bu işlem için yetkiniz yok.');
    expect(stored()).toHaveLength(0); // first-submit 403 is definite
  });

  it('double tap sends one call', async () => {
    let resolve!: (v: unknown) => void;
    const create = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const { btn, settle, count } = await setup({ createStockCount: create });
    await count('7');
    const b = btn('Sayımı gönder')!;
    b.click(); b.click();
    await settle();
    expect(create).toHaveBeenCalledTimes(1);
    resolve(created);
  });

  it('the note row is collapsed (aria-expanded=false) until "Not ekle"; OTHER shows it open', async () => {
    const { el, count, click } = await setup({});
    await count('7');
    expect(el.querySelector('#note')).toBeNull();
    expect(el.querySelector('.note-toggle')!.getAttribute('aria-expanded')).toBe('false');
    await click('Not ekle');
    expect(el.querySelector('#note')).not.toBeNull();
  });

  it('OTHER needs a note; with a note it is sent trimmed', async () => {
    const create = vi.fn().mockResolvedValue(created);
    const { el, count, click, typeIn, btn } = await setup({ createStockCount: create });
    await count('7');
    await click('Diğer');
    expect(btn('Sayımı gönder')!.disabled).toBe(true);
    expect(el.textContent).toContain('not yazmalısınız');
    await typeIn('#note', '   ');
    expect(btn('Sayımı gönder')!.disabled).toBe(true);
    await typeIn('#note', ' koli açık ');
    await click('Sayımı gönder');
    expect(create.mock.calls[0][0][0]).toMatchObject({ reason: 'OTHER', note: 'koli açık' });
  });

  it('0 is allowed', async () => {
    const create = vi.fn().mockResolvedValue(created);
    const { count, click } = await setup({ createStockCount: create });
    await count('0');
    await click('Sayımı gönder');
    expect(create.mock.calls[0][0][0].countedQuantity).toBe('0.000');
  });

  it.each(['abc', '1.5', '1.000', '-1', '1000000000', '1,5', ''])('rejects %j on an integral unit', async (v) => {
    const create = vi.fn();
    const { btn, count } = await setup({ createStockCount: create });
    await count(v);
    expect(btn('Sayımı gönder')!.disabled).toBe(true);
  });

  it('comma decimal accepted on fractional unit', async () => {
    const create = vi.fn().mockResolvedValue(created);
    const fr = variant({ unit: { unitId: 2, code: 'KG', name: 'Kg', allowsFractionalQuantity: true } });
    const { count, click } = await setup({ createStockCount: create, getVariant: vi.fn().mockResolvedValue(fr) });
    await count('2,5');
    await click('Sayımı gönder');
    expect(create.mock.calls[0][0][0].countedQuantity).toBe('2.500');
  });

  it('non-numeric Varyant No is rejected without a call', async () => {
    const getVariant = vi.fn();
    const { load, el } = await setup({ getVariant });
    await load('4a');
    expect(getVariant).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Geçerli bir Varyant No');
  });

  it('restart: same user offered a resend with the stored key', async () => {
    seed([rec()]);
    const create = vi.fn().mockResolvedValue(created);
    const { el, click } = await setup({ createStockCount: create });
    expect(el.textContent).toContain('Sonucu bilinmiyor');
    await click('Tekrar dene');
    expect(create).toHaveBeenCalledWith([rec().line], 'k-old');
    expect(stored()).toHaveLength(0);
  });

  it('Durumu kontrol et resends with the SAME key; replay settles and deletes', async () => {
    seed([rec()]);
    const create = vi.fn().mockResolvedValue(created);
    const { el, click } = await setup({ createStockCount: create });
    await click('Durumu kontrol et');
    expect(create).toHaveBeenCalledWith([rec().line], 'k-old');
    expect(el.textContent).toContain('Onay bekliyor');
    expect(stored()).toHaveLength(0);
  });

  it('check status: a false scan match (cancelled earlier count) never deletes the record', async () => {
    seed([rec()]);
    const list = vi.fn().mockResolvedValue({ items: [{ stockCountId: 7, status: 'CANCELLED', createdAt: new Date().toISOString(), createdBy: { userId: 'u1' } }] });
    const { el, click } = await setup({
      createStockCount: vi.fn().mockRejectedValue(err(503)),
      listStockCounts: list,
      getStockCount: vi.fn().mockResolvedValue({ value: stockCount({ stockCountId: 7, status: 'CANCELLED' }), etag: '"c1"' }),
    });
    await click('Durumu kontrol et');
    expect(el.textContent).toContain('Benzer bir sayım görünüyor');
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ createdBy: 'me' }));
    expect(el.textContent).toContain('Sonucu bilinmiyor');
    expect(stored()).toHaveLength(1);
  });

  it.each([[400, 'VALIDATION_FAILED'], [403, 'FORBIDDEN']])('resend %s keeps the record (may be saved)', async (status, code) => {
    seed([rec()]);
    const { el, click } = await setup({ createStockCount: vi.fn().mockRejectedValue(err(status, code)) });
    await click('Tekrar dene');
    expect(stored()).toHaveLength(1);
    expect(el.textContent).toContain('kaydedilmiş olabilir, listeyi kontrol edin');
    expect(el.textContent).toContain('Sonucu bilinmiyor');
  });

  it.each([[401, 'X'], [408, 'X'], [412, 'X'], [429, 'RATE_LIMITED']])('%s keeps the record locked', async (status, code) => {
    const { el, count, click } = await setup({ createStockCount: vi.fn().mockRejectedValue(err(status, code)) });
    await count('7');
    await click('Sayımı gönder');
    expect(stored()).toHaveLength(1);
    expect(el.textContent).toContain('Sonucu bilinmiyor');
  });

  it.each([404, 428])('submit %s deletes; resend %s deletes', async (status) => {
    const first = await setup({ createStockCount: vi.fn().mockRejectedValue(err(status)) });
    await first.count('7');
    await first.click('Sayımı gönder');
    expect(stored()).toHaveLength(0);
    TestBed.resetTestingModule();
    seed([rec()]);
    const second = await setup({ createStockCount: vi.fn().mockRejectedValue(err(status)) });
    await second.click('Tekrar dene');
    expect(stored()).toHaveLength(0);
  });

  it('resend double tap sends one request', async () => {
    seed([rec()]);
    let resolve!: (v: unknown) => void;
    const create = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const { btn, settle } = await setup({ createStockCount: create });
    const b = btn('Tekrar dene')!;
    b.click(); b.click();
    await settle();
    expect(create).toHaveBeenCalledTimes(1);
    resolve(created);
  });

  it('scan hint ignores other users\' counts', async () => {
    seed([rec()]);
    const getStockCount = vi.fn();
    const list = vi.fn().mockResolvedValue({ items: [{ stockCountId: 7, status: 'SUBMITTED', createdAt: new Date().toISOString(), createdBy: { userId: 'u2' } }] });
    const { el, click } = await setup({ createStockCount: vi.fn().mockRejectedValue(err(503)), listStockCounts: list, getStockCount });
    await click('Durumu kontrol et');
    expect(getStockCount).not.toHaveBeenCalled();
    expect(el.textContent).not.toContain('Benzer bir sayım görünüyor');
  });

  it('record read error blocks submit: no key minted, no call', async () => {
    const create = vi.fn();
    const orig = fakeKv.get;
    fakeKv.get = async () => { throw new Error('read'); };
    const { el, count, btn, f, settle } = await setup({ createStockCount: create });
    await count('7');
    expect(el.textContent).toContain('okunamadı');
    btn('Sayımı gönder')!.click();
    await settle();
    fakeKv.get = orig;
    expect(create).not.toHaveBeenCalled();
    expect(stored()).toHaveLength(0);
    void f;
  });

  it('submit with an unresolved record (appeared after load) warns and sends nothing', async () => {
    const create = vi.fn();
    const { el, count, click } = await setup({ createStockCount: create });
    await count('7');
    seed([rec()]);
    await click('Sayımı gönder');
    expect(create).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Sonucu bilinmeyen bir sayım var');
    expect(stored()).toHaveLength(1);
    expect(stored()[0].key).toBe('k-old');
  });

  it.each([
    ['IDEMPOTENCY_KEY_REUSED', 409, 'farklı bir sayımla'],
    ['COUNT_PENDING', 409, 'onay bekleyen bir sayım zaten var'],
    ['FRACTION_NOT_ALLOWED', 409, 'ondalık miktar girilemez'],
  ])('%s message is shown', async (code, status, text) => {
    const { el, count, click } = await setup({ createStockCount: vi.fn().mockRejectedValue(err(status, code)) });
    await count('7');
    await click('Sayımı gönder');
    expect(el.textContent).toContain(text);
    expect(stored()).toHaveLength(0);
  });

  it('note over 500 characters is rejected', async () => {
    const { el, count, click, typeIn, btn } = await setup({ createStockCount: vi.fn() });
    await count('7');
    await click('Not ekle');
    await typeIn('#note', 'x'.repeat(501));
    expect(el.textContent).toContain('en fazla 500');
    expect(btn('Sayımı gönder')!.disabled).toBe(true);
    await typeIn('#note', 'x'.repeat(500));
    expect(btn('Sayımı gönder')!.disabled).toBe(false);
  });

  it.each(['0', '2147483648'])('Varyant No %s is rejected without a call', async (id) => {
    const getVariant = vi.fn();
    const { load, el } = await setup({ getVariant });
    await load(id);
    expect(getVariant).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Geçerli bir Varyant No');
  });

  it('getVariant 404 is shown', async () => {
    const { load, el } = await setup({ getVariant: vi.fn().mockRejectedValue(err(404, 'VARIANT_NOT_FOUND')) });
    await load();
    expect(el.textContent).toContain('kayıtlı ürün bulunamadı');
  });

  it('warehouse-only user defaults to WAREHOUSE and sees no shelf button', async () => {
    const create = vi.fn().mockResolvedValue(created);
    const { el, count, click } = await setup({ createStockCount: create }, { permissions: ['Stock.Count.Warehouse'] });
    expect(el.querySelector('#loc-shelf')).toBeNull();
    expect(el.querySelector('#loc-wh')).not.toBeNull();
    await count('7');
    await click('Sayımı gönder');
    expect(create.mock.calls[0][0][0].location).toBe('WAREHOUSE');
  });

  it('user without count permission sees the no-permission view', async () => {
    const { el } = await setup({}, { permissions: ['Stock.Read'] });
    expect(el.textContent).toContain('Sayım yapma yetkiniz yok');
    expect(el.querySelector('#vid')).toBeNull();
  });

  it('corrupt storage: no crash, put works, raw value kept aside', async () => {
    mem.set(KEY, '{not json');
    const create = vi.fn().mockResolvedValue(created);
    const { el, count, click } = await setup({ createStockCount: create });
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
    await count('7');
    await click('Sayımı gönder');
    expect(create).toHaveBeenCalledTimes(1);
    expect(mem.get(KEY + '.corrupt')).toBe('{not json');
  });

  it('Vazgeç asks, then deletes the record', async () => {
    seed([rec()]);
    const { el, click } = await setup({});
    await click('Vazgeç');
    expect(stored()).toHaveLength(1);
    await click('Evet, vazgeç');
    expect(stored()).toHaveLength(0);
    expect(el.querySelector('#vid')).not.toBeNull();
  });

  it('restart: other user gets none, expired record purged', async () => {
    seed([rec({ userId: 'other' }), rec({ createdAt: Date.now() - PENDING_RECEIVE_TTL_MS - 1 })]);
    const { el } = await setup({});
    expect(el.textContent).not.toContain('Sonucu bilinmiyor');
    expect(stored().map((r) => r.userId)).toEqual(['other']);
  });

  it('write failure of the record: no POST', async () => {
    const create = vi.fn();
    const { count, click, el } = await setup({ createStockCount: create });
    fakeKv.set = async () => { throw new Error('disk full'); };
    await count('7');
    await click('Sayımı gönder');
    fakeKv.set = async (k: string, v: string) => void mem.set(k, v);
    expect(create).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Cihaz kaydı yazılamadı');
  });

  it('dock item and guard accept either count permission, nothing else', () => {
    const labels = (p: string[]) => visibleNavItems({ permissions: p }).map((i) => i.label);
    expect(labels(['Stock.Count.Shelf'])).toContain('Sayım');
    expect(labels(['Stock.Count.Warehouse'])).toContain('Sayım');
    expect(labels(['Stock.Read'])).not.toContain('Sayım');
    let perms = ['Stock.Count.Warehouse'];
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: SessionService, useValue: { currentUser: () => ({ permissions: perms }) } }] });
    const guard = (p: string[]) => {
      perms = p;
      return TestBed.runInInjectionContext(() => permissionGuard('Stock.Count.Shelf', 'Stock.Count.Warehouse')({} as never, {} as never));
    };
    expect(guard(['Stock.Count.Warehouse'])).toBe(true);
    const denied = guard(['Stock.Read']);
    expect(TestBed.inject(Router).serializeUrl(denied as never)).toBe('/ana');
  });
});

describe('M07 own counts list', () => {
  async function listSetup(api: Record<string, unknown>) {
    TestBed.configureTestingModule({
      imports: [CountListComponent],
      providers: [
        provideRouter([]),
        { provide: PENDING_KV, useValue: fakeKv },
        { provide: ApiClient, useValue: api },
        { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: PERMS }), expire: vi.fn() } },
      ],
    });
    const f = TestBed.createComponent(CountListComponent);
    const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
    await settle();
    return { el: f.nativeElement as HTMLElement, settle };
  }
  const item = (id: number, by: string, status = 'SUBMITTED') => ({ stockCountId: id, status, lineCount: 1, createdAt: 'T', createdBy: { userId: by, displayName: by }, closedAt: null });

  it('lists own counts via createdBy=me; cancel (SUBMITTED only) uses the fresh ETag and reloads', async () => {
    const list = vi.fn().mockResolvedValueOnce({ items: [item(1, 'u1'), item(3, 'u1', 'APPROVED')] }).mockResolvedValue({ items: [item(3, 'u1', 'APPROVED')] });
    const cancel = vi.fn().mockResolvedValue({ value: stockCount(), etag: '"c2"' });
    const { el, settle } = await listSetup({ listStockCounts: list, getStockCount: vi.fn().mockResolvedValue({ value: stockCount(), etag: '"c1"' }), cancelStockCount: cancel });
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ createdBy: 'me' }));
    expect(el.textContent).toContain('Sayım 1');
    expect(el.textContent).toContain('Onay bekliyor');
    const cancels = [...el.querySelectorAll('button')].filter((b) => b.textContent?.includes('İptal et'));
    expect(cancels).toHaveLength(1);
    cancels[0].click();
    await settle();
    expect(cancel).not.toHaveBeenCalled(); // confirm step first
    [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('Evet, iptal et'))!.click();
    await settle();
    expect(cancel).toHaveBeenCalledWith(1, '"c1"');
    expect(el.textContent).not.toContain('Sayım 1');
  });

  it('cancel STALE_VERSION shows a message and reloads', async () => {
    const list = vi.fn().mockResolvedValue({ items: [item(1, 'u1')] });
    const { el, settle } = await listSetup({ listStockCounts: list, getStockCount: vi.fn().mockResolvedValue({ value: stockCount(), etag: '"c1"' }), cancelStockCount: vi.fn().mockRejectedValue(err(409, 'STALE_VERSION')) });
    [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('İptal et'))!.click();
    await settle();
    [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('Evet, iptal et'))!.click();
    await settle();
    expect(el.textContent).toContain('Sayım değişti');
    expect(list).toHaveBeenCalledTimes(2);
  });

  it('cancel 409 shows a message and reloads', async () => {
    const list = vi.fn().mockResolvedValue({ items: [item(1, 'u1')] });
    const { el, settle } = await listSetup({ listStockCounts: list, getStockCount: vi.fn().mockResolvedValue({ value: stockCount(), etag: '"c1"' }), cancelStockCount: vi.fn().mockRejectedValue(err(409, 'INVALID_STATE_TRANSITION')) });
    [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('İptal et'))!.click();
    await settle();
    [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('Evet, iptal et'))!.click();
    await settle();
    expect(el.textContent).toContain('artık iptal edilemez');
    expect(list).toHaveBeenCalledTimes(2);
  });
});

describe('M07 own counts list: cancel confirm', () => {
  it('no API call before confirm; Vazgeç closes the confirm without a call', async () => {
    const getStockCount = vi.fn();
    const cancelStockCount = vi.fn();
    TestBed.configureTestingModule({
      imports: [CountListComponent],
      providers: [provideRouter([]), { provide: PENDING_KV, useValue: fakeKv },
        { provide: ApiClient, useValue: { listStockCounts: vi.fn().mockResolvedValue({ items: [{ stockCountId: 1, status: 'SUBMITTED', lineCount: 1, createdAt: 'T', createdBy: { userId: 'u1', displayName: 'u1' }, closedAt: null }] }), getStockCount, cancelStockCount } },
        { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u1', permissions: PERMS }), expire: vi.fn() } }],
    });
    const f = TestBed.createComponent(CountListComponent);
    const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
    await settle();
    const el = f.nativeElement as HTMLElement;
    const click = async (l: string) => { [...el.querySelectorAll('button')].find((b) => b.textContent?.includes(l))!.click(); await settle(); };
    await click('İptal et');
    expect(el.textContent).toContain('Geri alınamaz');
    expect(getStockCount).not.toHaveBeenCalled();
    expect(cancelStockCount).not.toHaveBeenCalled();
    await click('Vazgeç');
    expect(el.textContent).not.toContain('Geri alınamaz');
    expect(cancelStockCount).not.toHaveBeenCalled();
  });
});

describe('PendingCountStore', () => {
  const store = () => { TestBed.configureTestingModule({ providers: [{ provide: PENDING_KV, useValue: fakeKv }] }); return TestBed.inject(PendingCountStore); };

  it('put and remove keep another user\'s record', async () => {
    seed([rec({ userId: 'other', key: 'k-o' })]);
    const s = store();
    await s.put(rec());
    expect(stored().map((r) => r.userId).sort()).toEqual(['other', 'u1']);
    await s.put(rec({ key: 'k-new' }));
    expect(stored().filter((r) => r.userId === 'u1').map((r) => r.key)).toEqual(['k-new']);
    await s.remove('u1');
    expect(stored().map((r) => r.userId)).toEqual(['other']);
  });

  it('TTL boundary: just under 24 h kept, at/over dropped', async () => {
    const now = Date.now();
    vi.spyOn(Date, 'now').mockReturnValue(now);
    seed([rec({ userId: 'a', createdAt: now - PENDING_RECEIVE_TTL_MS + 1000 }), rec({ userId: 'b', createdAt: now - PENDING_RECEIVE_TTL_MS }), rec({ userId: 'c', createdAt: now - PENDING_RECEIVE_TTL_MS - 1000 })]);
    const s = store();
    expect(await s.get('a')).not.toBeNull();
    expect(await s.get('b')).toBeNull();
    expect(await s.get('c')).toBeNull();
    vi.restoreAllMocks();
  });

  it.each([
    ['bad location', { line: { variantId: 42, location: 'MARS', countedQuantity: '1.000', reason: 'COUNT' } }],
    ['bad reason', { line: { variantId: 42, location: 'WAREHOUSE', countedQuantity: '1.000', reason: 'WHY' } }],
    ['bad note', { line: { variantId: 42, location: 'WAREHOUSE', countedQuantity: '1.000', reason: 'COUNT', note: 5 } }],
    ['missing line', { line: undefined }],
  ])('malformed record (%s) is dropped; other users\' records survive', async (_n, over) => {
    seed([rec({ userId: 'other' }), rec(over as Partial<PendingCount>)]);
    const s = store();
    expect(await s.get('u1')).toBeNull();
    expect(await s.get('other')).not.toBeNull();
    expect(stored().map((r) => r.userId)).toEqual(['other']);
  });
});

describe('M07 "Sıradaki ürünü say" (client-only continuation)', () => {
  it('starts a fresh count on the same place; product, quantity, reason and note are cleared', async () => {
    const create = vi.fn().mockResolvedValue(created);
    const { el, click, count, typeIn } = await setup({ createStockCount: create }, { permissions: ['Stock.Count.Shelf', 'Stock.Count.Warehouse'] });
    await click('Depo');
    await count('7');
    await click('Hasar');
    await click('Not ekle');
    await typeIn('#note', 'kırık');
    await click('Sayımı gönder');
    expect(el.textContent).toContain('Onay bekliyor');
    await click('Sıradaki ürünü say');
    expect(el.textContent).not.toContain('Sayım gönderildi');
    expect((el.querySelector('#vid') as HTMLInputElement).value).toBe('');
    expect(el.querySelector('#qty')).toBeNull();
    expect(el.querySelector('#loc-wh')?.getAttribute('aria-pressed')).toBe('true');
    expect(el.querySelector('#loc-shelf')?.getAttribute('aria-pressed')).toBe('false');
    await count('3');
    expect(el.querySelector('.chip[aria-pressed=true]')?.textContent?.trim()).toBe('Sayım');
    expect(el.querySelector('#note')).toBeNull(); // collapsed and emptied
    await click('Sayımı gönder');
    expect(create.mock.calls[1][0][0]).toMatchObject({ location: 'WAREHOUSE', countedQuantity: '3.000', reason: 'COUNT' });
    expect(create.mock.calls[1][1]).not.toBe(create.mock.calls[0][1]); // a new count gets a new idempotency key
  });

  it('place selection is never colour-only: check badge plus aria-pressed', async () => {
    const { el, click } = await setup({}, { permissions: ['Stock.Count.Shelf', 'Stock.Count.Warehouse'] });
    expect(el.querySelector('#loc-shelf .ck svg')).not.toBeNull();
    expect(el.querySelector('#loc-wh .ck svg')).toBeNull();
    await click('Depo');
    expect(el.querySelector('#loc-wh .ck svg')).not.toBeNull();
    expect(el.querySelector('#loc-shelf .ck svg')).toBeNull();
  });
});
