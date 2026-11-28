import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { parseReceiveQuantity, triggerRef } from './repl-common';
import { ReplenishmentDetailComponent } from './repl-detail';
import { ShipmentListComponent } from './ship-list';

const problem = (status: number, code: string) => new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z' } as never);
const unit = { unitId: 1, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false };
const user = { userId: 'u', displayName: 'Ali' };
const sh = (o: Record<string, unknown> = {}) => ({
  shipmentId: 3001, replenishmentRequestId: 7001, variantId: 1042, sku: 'SKU-1042', productFamilyName: 'Çivi', unit, quantity: '4.000', status: 'IN_TRANSIT',
  shippedAt: '2026-11-14T10:00:00Z', shippedBy: user, receivedQuantity: null, discrepancyQuantity: null, receivedAt: null, receivedBy: null,
  resolution: null, resolutionReason: null, resolvedAt: null, resolvedBy: null, etag: '"s1"', ...o,
});
const disc = (o: Record<string, unknown> = {}) => sh({ status: 'DISCREPANCY', receivedQuantity: '1.000', discrepancyQuantity: '3.000', receivedAt: '2026-11-14T12:00:00Z', receivedBy: user, ...o });
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const wait = (ms = 350) => new Promise((r) => setTimeout(r, ms));

/** Mock list: pageSize 1 answers lane counts, anything else returns the items. */
const lister = (items: unknown[], counts = { IN_TRANSIT: 2, DISCREPANCY: 0 } as Record<string, number>) =>
  vi.fn().mockImplementation(async (q: { pageSize?: number; status?: string[] }) =>
    q.pageSize === 1 ? { items: [], totalCount: counts[q.status?.[0] ?? ''] ?? 0, page: 1, pageSize: 1 } : { items, totalCount: items.length, page: 1, pageSize: 25 });

function configure(permissions: string[], api: Record<string, unknown>, query: Record<string, string | string[]> = {}) {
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
  return { el: fixture.nativeElement as HTMLElement, flush };
}
const press = async (root: Element, label: string, flush: () => Promise<void>) => {
  [...root.querySelectorAll('button')].find((b) => text(b) === label || b.getAttribute('aria-label')?.startsWith(label))!.click();
  await flush();
};
const type = async (el: Element, selector: string, v: string, flush: () => Promise<void>) => {
  const input = el.querySelector<HTMLInputElement>(selector)!;
  input.value = v;
  input.dispatchEvent(new Event('input'));
  await flush();
};
const modal = (el: Element) => el.querySelector('.modal')!;
const rowButtons = (el: Element) => [...el.querySelectorAll('tbody td.act button, tbody td.act .muted')].map((b) => text(b));

describe('W10 helpers', () => {
  it('receive precheck: 0 is valid, max is shipped, fraction and sign rules', () => {
    expect(parseReceiveQuantity('0', false, 4000n, 'ADT').value).toBe('0.000');
    expect(parseReceiveQuantity('4', false, 4000n, 'ADT').value).toBe('4.000');
    expect(parseReceiveQuantity('5', false, 4000n, 'ADT').error).toBe('Sevk edilenden fazla girilemez. En çok 4 ADT.');
    expect(parseReceiveQuantity('1,5', false, 4000n, 'ADT').error).toBe('Bu birimde ondalık miktar girilemez.');
    expect(parseReceiveQuantity('1,5', true, 4000n, 'ADT').value).toBe('1.500');
    expect(parseReceiveQuantity('-1', true, 4000n, 'ADT').error).toBe('Miktar negatif olamaz.');
    expect(parseReceiveQuantity('', true, 4000n, 'ADT').error).toBe('Sayılan miktarı yazın.');
    expect(parseReceiveQuantity('x', true, 4000n, 'ADT').error).toBe('Geçerli bir miktar yazın.');
    expect(parseReceiveQuantity('1,2345', true, 4000n, 'ADT').error).toBe('En çok 3 ondalık girilebilir.');
  });
  it('maps the new trigger references to plain text', () => {
    expect(triggerRef('RECEIPT', 3001)).toEqual({ text: 'Sevk #3001', link: null });
    expect(triggerRef('REMAINDER_CANCEL', 7001)).toEqual({ text: 'Talep #7001', link: null });
  });
});

describe('Teslimler list', () => {
  it('lane default follows role; button sets follow status and permission', async () => {
    const list = lister([sh(), disc({ shipmentId: 3002 }), sh({ shipmentId: 3003, status: 'RECEIVED', receivedQuantity: '4.000' })], { IN_TRANSIT: 2, DISCREPANCY: 1 });
    configure(['Stock.Read', 'Replenishment.Receive'], { listReplenishmentShipments: list });
    const shelf = await mount(ShipmentListComponent);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ status: ['IN_TRANSIT'], sort: '-shippedAt' }));
    expect(shelf.el.querySelector('[aria-label="Görünüm"] [aria-checked="true"]')?.textContent).toContain('Yolda');
    expect(rowButtons(shelf.el)).toEqual(['Teslim al', 'Yönetici bekleniyor']);
    TestBed.resetTestingModule();

    const l2 = lister([disc()], { IN_TRANSIT: 2, DISCREPANCY: 1 });
    configure(['Stock.Read', 'Replenishment.Receive', 'Discrepancy.Resolve'], { listReplenishmentShipments: l2 });
    const mgr = await mount(ShipmentListComponent);
    expect(l2).toHaveBeenCalledWith(expect.objectContaining({ status: ['DISCREPANCY'] }));
    expect(rowButtons(mgr.el)).toEqual(['Farkı çöz']);
    TestBed.resetTestingModule();

    const l3 = lister([disc()], { IN_TRANSIT: 2, DISCREPANCY: 0 });
    configure(['Stock.Read', 'Discrepancy.Resolve'], { listReplenishmentShipments: l3 });
    await mount(ShipmentListComponent);
    expect(l3).toHaveBeenCalledWith(expect.objectContaining({ status: ['IN_TRANSIT'] }));
    TestBed.resetTestingModule();

    const l4 = lister([sh()]);
    configure(['Stock.Read'], { listReplenishmentShipments: l4 });
    const ro = await mount(ShipmentListComponent);
    expect(l4).toHaveBeenCalledWith(expect.objectContaining({ status: undefined }));
    expect(rowButtons(ro.el)).toEqual([]);
  });

  it('deep link sends repeated statuses and shows removable context chips; bad params are dropped with a note', async () => {
    const list = lister([sh()]);
    configure(['Stock.Read'], { listReplenishmentShipments: list }, { durum: ['alindi', 'cozuldu'], talep: '7001', varyant: 'abc' });
    const { el } = await mount(ShipmentListComponent);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ status: ['RECEIVED', 'RESOLVED'], requestId: 7001, variantId: undefined }));
    expect(text(el.querySelector('.context-chip'))).toContain('Talep #7001');
    expect(el.textContent).toContain('Geçersiz filtre kaldırıldı.');
  });

  it('empty lanes and 403 have their own copy', async () => {
    configure(['Stock.Read', 'Replenishment.Receive'], { listReplenishmentShipments: lister([], { IN_TRANSIT: 0, DISCREPANCY: 0 }) });
    expect((await mount(ShipmentListComponent)).el.textContent).toContain('Yolda sevk yok');
    TestBed.resetTestingModule();
    configure(['Stock.Read'], { listReplenishmentShipments: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    expect((await mount(ShipmentListComponent)).el.textContent).toContain('Bu sayfayı görüntüleme yetkiniz yok.');
  });

  describe('receive dialog', () => {
    const R = ['Stock.Read', 'Replenishment.Receive'];
    const open = async (api: Record<string, unknown>) => {
      configure(R, { listReplenishmentShipments: lister([sh()]), ...api });
      const m = await mount(ShipmentListComponent);
      await press(m.el, 'Sevk #3001 teslim al', m.flush);
      return m;
    };

    it('starts empty (count-blind), prechecks, shows consequence, copy comes from the response status', async () => {
      const receive = vi.fn().mockResolvedValue({ value: disc(), etag: '"s2"' });
      const { el, flush } = await open({ receiveReplenishmentShipment: receive });
      expect(el.querySelector<HTMLInputElement>('#c-in')!.value).toBe('');
      await press(modal(el), 'Teslim al', flush);
      expect(receive).not.toHaveBeenCalled();
      expect(text(el.querySelector('#c-err'))).toBe('Sayılan miktarı yazın.');
      await type(el, '#c-in', '5', flush);
      expect(text(el.querySelector('#c-err'))).toBe('Sevk edilenden fazla girilemez. En çok 4 ADT.');
      await type(el, '#c-in', '1', flush);
      await wait();
      await flush();
      expect(text(el.querySelector('#c-cons'))).toContain('3 ADT eksik.');
      expect(text(modal(el).querySelector('.modal-acts .btn-primary'))).toBe('Eksik olarak teslim al');
      await press(modal(el), 'Eksik olarak teslim al', flush);
      expect(receive).toHaveBeenCalledWith(3001, '1.000', '"s1"', expect.any(String));
      expect(el.querySelector('.modal')).toBeNull();
      expect(el.textContent).toContain('1 ADT teslim alındı, 3 ADT eksik. Fark yönetici onayına gönderildi.');
    });

    it('full count shows the OK consequence and the RECEIVED copy; "Tamamı geldi" fills the field', async () => {
      const receive = vi.fn().mockResolvedValue({ value: sh({ status: 'RECEIVED', receivedQuantity: '4.000' }), etag: '"s2"' });
      const { el, flush } = await open({ receiveReplenishmentShipment: receive });
      await press(modal(el), 'Tamamı geldi (4)', flush);
      expect(el.querySelector<HTMLInputElement>('#c-in')!.value).toBe('4');
      expect(text(el.querySelector('#c-cons'))).toContain('Tamamı geldi. Raf stoğu 4 ADT artar.');
      await press(modal(el), 'Teslim al', flush);
      expect(el.textContent).toContain('4 ADT teslim alındı. Raf stoğu güncellendi.');
    });

    it('zero count needs the confirm checkbox; zero copy follows the response', async () => {
      const receive = vi.fn().mockResolvedValue({ value: disc({ receivedQuantity: '0.000', discrepancyQuantity: '4.000' }), etag: '"s2"' });
      const { el, flush } = await open({ receiveReplenishmentShipment: receive });
      await type(el, '#c-in', '0', flush);
      await wait();
      await flush();
      expect(text(el.querySelector('#c-cons'))).toContain('Hiçbiri gelmedi.');
      expect(el.querySelector('#c-zero')).not.toBeNull();
      await press(modal(el), 'Hiç gelmedi olarak kaydet', flush);
      expect(receive).not.toHaveBeenCalled();
      el.querySelector<HTMLInputElement>('#c-zero')!.click();
      await flush();
      await press(modal(el), 'Hiç gelmedi olarak kaydet', flush);
      expect(receive).toHaveBeenCalledWith(3001, '0.000', '"s1"', expect.any(String));
      expect(el.textContent).toContain('Hiçbir ürün teslim alınmadı. 4 ADT fark yönetici onayına gönderildi.');
    });

    it('network failure keeps the key; a body change regenerates it; key-reuse and busy errors stay open', async () => {
      const receive = vi.fn()
        .mockRejectedValueOnce(new NetworkError(new TypeError('net')))
        .mockRejectedValueOnce(problem(503, 'SERVICE_BUSY'))
        .mockRejectedValueOnce(problem(409, 'IDEMPOTENCY_KEY_REUSED'))
        .mockResolvedValue({ value: sh({ status: 'RECEIVED', receivedQuantity: '3.000' }), etag: '"s2"' });
      const { el, flush } = await open({ receiveReplenishmentShipment: receive });
      await type(el, '#c-in', '3', flush);
      await press(modal(el), 'Eksik olarak teslim al', flush);
      expect(el.textContent).toContain('Bağlantı koptu. İşlemin kaydedilip kaydedilmediği belli değil');
      await press(modal(el), 'Eksik olarak teslim al', flush);
      expect(el.textContent).toContain('Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.');
      await press(modal(el), 'Eksik olarak teslim al', flush);
      expect(el.textContent).toContain('İstek yenilenemedi, bir kez daha deneyin.');
      const keys = receive.mock.calls.map((c) => c[3]);
      expect(keys[1]).toBe(keys[0]);
      expect(keys[2]).toBe(keys[1]);
      await type(el, '#c-in', '2', flush);
      await press(modal(el), 'Eksik olarak teslim al', flush);
      expect(receive.mock.calls[3][3]).not.toBe(keys[2]);
      expect(el.querySelector('.modal')).toBeNull();
    });

    it.each([
      ['QUANTITY_EXCEEDS_SHIPPED', 'Sevk edilenden fazla girilemez. En çok 4 ADT.'],
      ['FRACTION_NOT_ALLOWED', 'Bu birimde ondalık miktar girilemez.'],
    ])('%s stays open with a field error', async (code, msg) => {
      const { el, flush } = await open({ receiveReplenishmentShipment: vi.fn().mockRejectedValue(problem(409, code)) });
      await type(el, '#c-in', '2', flush);
      await press(modal(el), 'Eksik olarak teslim al', flush);
      expect(el.querySelector('.modal')).not.toBeNull();
      expect(text(el.querySelector('#c-err'))).toBe(msg);
    });

    it('stale closes the dialog, reloads and warns; 403 hides the buttons', async () => {
      const list = lister([sh()]);
      configure(R, { listReplenishmentShipments: list, receiveReplenishmentShipment: vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockRejectedValueOnce(problem(403, 'FORBIDDEN')) });
      const { el, flush } = await mount(ShipmentListComponent);
      await press(el, 'Sevk #3001 teslim al', flush);
      await type(el, '#c-in', '2', flush);
      await press(modal(el), 'Eksik olarak teslim al', flush);
      await flush();
      expect(el.querySelector('.modal')).toBeNull();
      expect(el.textContent).toContain('Sevk siz işlem yaparken değişti. Güncel hali yüklendi');
      expect(list.mock.calls.filter((c) => c[0].pageSize === 25).length).toBe(2);
      await press(el, 'Sevk #3001 teslim al', flush);
      await type(el, '#c-in', '2', flush);
      await press(modal(el), 'Eksik olarak teslim al', flush);
      await flush();
      expect(el.textContent).toContain('Bu işlem için yetkiniz yok.');
      expect(rowButtons(el)).toEqual([]);
    });
  });

  describe('resolve dialog', () => {
    const M = ['Stock.Read', 'Discrepancy.Resolve'];
    it('needs a choice and a reason; WRITE_OFF turns the primary into the danger "Zayi yaz"; key reused after network failure', async () => {
      const resolve = vi.fn()
        .mockRejectedValueOnce(new NetworkError(new TypeError('net')))
        .mockResolvedValue({ value: sh({ status: 'RESOLVED', receivedQuantity: '1.000', discrepancyQuantity: '3.000', resolution: 'WRITE_OFF' }), etag: '"s3"' });
      configure(M, { listReplenishmentShipments: lister([disc()], { IN_TRANSIT: 0, DISCREPANCY: 1 }), resolveReplenishmentShipment: resolve });
      const { el, flush } = await mount(ShipmentListComponent);
      await press(el, 'Sevk #3001 farkı çöz', flush);
      expect(modal(el).textContent).toContain('Fark bölünemez');
      await press(modal(el), 'Çöz', flush);
      expect(text(el.querySelector('#r-err'))).toBe('Bir çözüm seçin.');
      el.querySelector<HTMLElement>('#res-1')!.click();
      await flush();
      const primary = modal(el).querySelector('.modal-acts .btn:last-child')!;
      expect(primary.classList.contains('btn-danger')).toBe(true);
      expect(text(primary)).toBe('Zayi yaz');
      await press(modal(el), 'Zayi yaz', flush);
      expect(text(el.querySelector('#r-err'))).toBe('Çözüm nedenini yazın.');
      await type(el, '#r-in', '  Kayıp  ', flush);
      await press(modal(el), 'Zayi yaz', flush);
      await press(modal(el), 'Zayi yaz', flush);
      expect(resolve).toHaveBeenCalledWith(3001, 'WRITE_OFF', 'Kayıp', '"s1"', expect.any(String));
      expect(resolve.mock.calls[1][4]).toBe(resolve.mock.calls[0][4]);
      expect(el.textContent).toContain('3 ADT zayi yazıldı.');
    });
  });
});

describe('W10 request detail', () => {
  const versioned = (v: unknown, etag = '"e1"') => ({ value: v, etag });
  const ev = (eventId: number, type: string, o: Record<string, unknown> = {}) => ({ eventId, type, oldQuantity: null, newQuantity: null, actor: null, occurredAt: '2026-11-14T09:00:00Z', reason: null, shipmentId: null, ...o });
  const embedded = (o: Record<string, unknown> = {}) => ({ shipmentId: 3001, quantity: '4.000', status: 'IN_TRANSIT', shippedAt: '2026-11-14T10:00:00Z', shippedBy: user, receivedQuantity: null, discrepancyQuantity: null, ...o });
  const request = (o: Record<string, unknown> = {}) => ({
    replenishmentRequestId: 7001, variantId: 1042, sku: 'SKU-1042', productFamilyName: 'Çivi', unit, isActive: true, status: 'PARTIALLY_SHIPPED',
    quantity: '20.000', initialQuantity: '20.000', triggerType: 'SALE', triggerReferenceId: 55, shelfQuantityAtTrigger: '4.000', shelfMinimumAtTrigger: '10.000',
    createdAt: '2026-11-13T10:15:00Z', cancelledAt: null, cancelledBy: null, cancelReason: null, reserved: '8.000', shipped: '4.000', remaining: '16.000', cancelled: '0.000',
    preparedAt: '2026-11-14T09:00:00Z', preparedBy: user, shipments: [embedded()], mayNoLongerBeNeeded: false, events: [ev(1, 'CREATED', { newQuantity: '20.000' })], ...o,
  });
  const tiles = (el: Element) => el.querySelectorAll('.repl-fulfil .stats > div').length;

  it('tile count is 4 normally and 5 once something was cancelled; COMPLETED sentence names received, cancelled and open difference', async () => {
    configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(request())) });
    expect(tiles((await mount(ReplenishmentDetailComponent)).el)).toBe(4);
    TestBed.resetTestingModule();
    const done = request({ status: 'COMPLETED', quantity: '10.000', shipped: '4.000', cancelled: '6.000', remaining: '0.000', reserved: '0.000', shipments: [embedded({ status: 'DISCREPANCY', receivedQuantity: '1.000', discrepancyQuantity: '3.000' })], events: [ev(2, 'REMAINDER_CANCELLED', { newQuantity: '6.000', reason: 'Gerekmiyor' }), ev(3, 'COMPLETED')] });
    configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(done)) });
    const { el } = await mount(ReplenishmentDetailComponent);
    expect(tiles(el)).toBe(5);
    const line = text(el.querySelector('.fulfil-line'));
    expect(line).toContain('Talep tamamlandı. 1 ADT rafa ulaştı. 6 ADT iptal edildi. Açık fark: 3 ADT, yönetici çözümü bekliyor.');
    expect(el.textContent).toContain('1 sevkte fark var.');
    expect(text(el.querySelector('.timeline'))).toContain('Kalan iptal edildi');
    expect(text(el.querySelector('.timeline'))).toContain('6 ADT · Neden: Gerekmiyor');
    expect(text(el.querySelector('.timeline'))).toContain('Talep tamamlandı');
  });

  it('Sevkler row buttons follow status and permission; receive opens from the detail and reloads', async () => {
    const receive = vi.fn().mockResolvedValue({ value: sh({ status: 'RECEIVED', receivedQuantity: '4.000' }), etag: '"s2"' });
    const get = vi.fn().mockResolvedValue(versioned(request({ status: 'SHIPPED', shipments: [embedded(), embedded({ shipmentId: 3002, status: 'DISCREPANCY', receivedQuantity: '1.000', discrepancyQuantity: '3.000' })] })));
    configure(['Stock.Read', 'Replenishment.Receive'], { getReplenishmentRequest: get, getReplenishmentShipment: vi.fn().mockResolvedValue({ value: sh(), etag: '"s1"' }), receiveReplenishmentShipment: receive });
    const { el, flush } = await mount(ReplenishmentDetailComponent);
    expect([...el.querySelectorAll('.ship-grid td[data-l="Eylem"]')].map((c) => text(c))).toEqual(['Teslim al', 'Yönetici bekleniyor']);
    expect(el.textContent).toContain('Yoldaki 1 sevk rafta sayılıp teslim alınmayı bekliyor.');
    await press(el, 'Sevk #3001 teslim al', flush);
    await press(el.querySelector('app-ship-dialog')!, 'Tamamı geldi (4)', flush);
    await press(modal(el), 'Teslim al', flush);
    expect(receive).toHaveBeenCalledWith(3001, '4.000', '"s1"', expect.any(String));
    expect(get).toHaveBeenCalledTimes(2);
    expect(el.textContent).toContain('4 ADT teslim alındı. Raf stoğu güncellendi.');
  });

  it('RESOLVED line loads only when a RESOLVED row exists', async () => {
    const list = vi.fn().mockResolvedValue({ items: [sh({ status: 'RESOLVED', resolution: 'RETURN_TO_WAREHOUSE', resolutionReason: 'Sayım hatası', resolvedBy: user, resolvedAt: '2026-11-15T09:00:00Z' })], totalCount: 1, page: 1, pageSize: 100 });
    configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(request())), listReplenishmentShipments: list });
    await mount(ReplenishmentDetailComponent);
    expect(list).not.toHaveBeenCalled();
    TestBed.resetTestingModule();
    configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(request({ shipments: [embedded({ status: 'RESOLVED', receivedQuantity: '1.000', discrepancyQuantity: '3.000' })] }))), listReplenishmentShipments: list });
    const { el } = await mount(ReplenishmentDetailComponent);
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ requestId: 7001 }));
    expect(text(el.querySelector('.res-line'))).toContain('Depoya iade: Sayım hatası · Ali');
  });

  describe('cancel remainder', () => {
    const C = ['Stock.Read', 'Replenishment.CancelRemainder'];
    const open = async (req: unknown, api: Record<string, unknown> = {}) => {
      configure(C, { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(req)), ...api });
      const m = await mount(ReplenishmentDetailComponent);
      await press(m.el.querySelector('.action-bar')!, 'Kalanı iptal et', m.flush);
      return m;
    };

    it('button only for the right states; preview follows shipped and in-transit; response status decides the copy', async () => {
      configure(['Stock.Read'], { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(request())) });
      expect((await mount(ReplenishmentDetailComponent)).el.querySelector('.action-bar')).toBeNull();
      TestBed.resetTestingModule();
      configure(C, { getReplenishmentRequest: vi.fn().mockResolvedValue(versioned(request({ status: 'SHIPPED' }))) });
      expect((await mount(ReplenishmentDetailComponent)).el.querySelector('.action-bar')).toBeNull();
      TestBed.resetTestingModule();

      const cancel = vi.fn().mockResolvedValue(versioned(request({ status: 'SHIPPED', cancelled: '16.000', remaining: '0.000' }), '"e2"'));
      const { el, flush } = await open(request(), { cancelReplenishmentRemainder: cancel });
      expect(modal(el).textContent).toContain('Yoldaki sevkler teslim alınana kadar talep Sevk edildi durumunda kalır.');
      expect(text(modal(el).querySelector('.facts-strip .warn'))).toContain('16 ADT');
      await press(modal(el), 'Kalanı iptal et', flush);
      expect(cancel).not.toHaveBeenCalled();
      expect(text(el.querySelector('#r-err'))).toBe('İptal nedenini yazın.');
      await type(el, '#r-in', ' Gerekmiyor ', flush);
      await press(modal(el), 'Kalanı iptal et', flush);
      expect(cancel).toHaveBeenCalledWith(7001, 'Gerekmiyor', '"e1"', expect.any(String));
      expect(el.textContent).toContain('16 ADT kalan iptal edildi. Yoldaki sevkler bekleniyor.');
    });

    it('preview with nothing shipped says cancelled; with nothing in transit says completes; stale reloads', async () => {
      const first = await open(request({ status: 'PREPARING', shipped: '0.000', shipments: [], remaining: '20.000' }));
      expect(modal(first.el).textContent).toContain('talep iptal edilmiş olur.');
      TestBed.resetTestingModule();
      const stale = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
      const second = await open(request({ shipments: [embedded({ status: 'RECEIVED', receivedQuantity: '4.000' })] }), { cancelReplenishmentRemainder: stale });
      expect(modal(second.el).textContent).toContain('talep tamamlanır.');
      await type(second.el, '#r-in', 'x', second.flush);
      await press(modal(second.el), 'Kalanı iptal et', second.flush);
      expect(second.el.querySelector('.modal')).toBeNull();
      expect(second.el.textContent).toContain('Talep siz işlem yaparken değişti.');
    });
  });
});
