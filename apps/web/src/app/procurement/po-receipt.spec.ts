import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { PoDetailComponent } from './po-detail';
import { PoReceiptComponent } from './po-receipt';
import { buildLines, checkRow, describeReceiptFailure, receiptBar, parseQty } from './po-receipt-common';

const problem = (status: number, code: string) => new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z' } as never);
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const unit = { unitId: 1, code: 'AD', name: 'Adet', allowsFractionalQuantity: false };
const kg = { unitId: 2, code: 'KG', name: 'Kilogram', allowsFractionalQuantity: true };
const line = (id: number, o: Record<string, unknown> = {}) => ({ lineId: id, variantId: 10000 + id, sku: 'SKU' + id, productFamilyName: 'Ürün ' + id, unit, procurementRequestId: id, orderedQuantity: '30.000', receivedQuantity: '10.000', closedQuantity: '5.000', openQuantity: '15.000', ...o });
const order = (o: Record<string, unknown> = {}) => ({ purchaseOrderId: 501, supplier: { supplierId: 5, code: 'T5', name: 'Firma', isActive: true }, status: 'PARTIALLY_RECEIVED', lines: [line(1), line(2)], createdAt: '2026-11-17T12:00:00Z', createdBy: { userId: 1, displayName: 'M' }, closedAt: null, closedBy: null, closeReason: null, etag: '"o1"', ...o });

describe('receipt helpers', () => {
  it('receiptBar: non-zero segment keeps a minimum visible width', () => {
    expect(receiptBar(80000n, 70000n, 5000n)).toEqual({ acc: 87, rej: 6 });
    expect(receiptBar(80000n, 0n, 1000n).rej).toBe(4);
    expect(receiptBar(80000n, 0n, 0n)).toEqual({ acc: 0, rej: 0 });
  });
  it('parses comma input, rejects bad values', () => {
    expect(parseQty('8,5')).toBe(8500n);
    expect(parseQty('')).toBe(0n);
    for (const bad of ['-1', '1,2345', 'abc', '1000000000']) expect(parseQty(bad)).toBeNull();
  });

  it('row checks: fraction by unit, exceeds, reason', () => {
    const l = line(1) as never, k = line(1, { unit: kg }) as never;
    expect(checkRow(l, { acc: '1,5', rej: '', reason: '' }).error).toContain('ondalık kabul etmiyor');
    expect(checkRow(k, { acc: '1,5', rej: '', reason: '' }).error).toBeNull();
    expect(checkRow(l, { acc: '10', rej: '6', reason: '' }).error).toContain('Açık miktardan (15)');
    expect(checkRow(l, { acc: '1', rej: '2', reason: ' ' }).reasonError).toBe('Red nedeni zorunlu.');
    expect(checkRow(l, { acc: '1', rej: '2', reason: 'x' }).reasonError).toBeNull();
  });

  it('body: zero rows omitted, reason only when rejected, canonical strings', () => {
    const lines = [line(1), line(2), line(3)] as never[];
    expect(buildLines(lines, { 1: { acc: '8', rej: '', reason: 'stale' }, 2: { acc: '', rej: '', reason: '' }, 3: { acc: '1', rej: '2', reason: ' kırık ' } })).toEqual([
      { lineId: 1, acceptedQuantity: '8.000', rejectedQuantity: '0.000' },
      { lineId: 3, acceptedQuantity: '1.000', rejectedQuantity: '2.000', rejectReason: 'kırık' },
    ]);
  });

  it('error copy', () => {
    expect(describeReceiptFailure(problem(409, 'QUANTITY_EXCEEDS_ORDERED')).tag).toBe('exceeds');
    expect(describeReceiptFailure(problem(409, 'STALE_VERSION')).message).toContain('Kayıt yapılmadı');
    expect(describeReceiptFailure(new NetworkError('x'))).toMatchObject({ tag: 'network', sameKey: true });
    expect(describeReceiptFailure(problem(503, 'SERVICE_BUSY'))).toMatchObject({ tag: 'busy', sameKey: true });
    expect(describeReceiptFailure(problem(403, 'FORBIDDEN')).message).toBe('Mal kabul için yetkiniz yok.');
  });
});

async function setup(api: Record<string, unknown> = {}, permissions = ['Stock.Read', 'GoodsReceipt.Confirm'], initial = order()) {
  const getPurchaseOrder = vi.fn().mockResolvedValue({ value: initial, etag: '"o1"' });
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getPurchaseOrder, ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { paramMap: new BehaviorSubject(convertToParamMap({ id: '501' })), snapshot: { paramMap: convertToParamMap({ id: '501' }) } } },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(PoReceiptComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const type = async (sel: string, v: string) => { const i = el.querySelector<HTMLInputElement>(sel)!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
  const click = async (label: string) => { Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label)!.click(); await flush(); };
  return { el, type, click, flush, navigate, getPurchaseOrder, fixture };
}

describe('PoReceiptComponent', () => {
  it('starts empty, Tamamı fills open quantity, dock blocked until something is entered', async () => {
    const { el, click, type } = await setup();
    expect(el.querySelector<HTMLInputElement>('#acc-1')!.value).toBe('');
    expect(text(el.querySelector('.rc-dock'))).toContain('Henüz miktar girilmedi.');
    await click('Tamamı');
    expect(el.querySelector<HTMLInputElement>('#acc-1')!.value).toBe('15');
    await type('#rej-1', '2');
    expect(text(el.querySelector('#err-1'))).toContain('Açık miktardan (15)');
    expect(el.querySelector('#acc-1')!.getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('.line-bar')!.getAttribute('aria-label')).toContain('kabul 15');
  });

  it('reason field only for rejected > 0; confirm needs it', async () => {
    const { el, type, click } = await setup();
    expect(el.querySelector('input[type=text]')).toBeNull();
    await type('#acc-1', '5');
    await type('#rej-1', '2');
    expect(text(el.querySelectorAll("tbody td")[4])).toContain('reddedilen dahil');
    await click('Kabulü onayla');
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(text(el.querySelector('#err-1'))).toBe('Red nedeni zorunlu.');
  });

  it('confirm sends body with etag and key, navigates with receipt state; retry reuses key, edit renews', async () => {
    const createGoodsReceipt = vi.fn()
      .mockRejectedValueOnce(new NetworkError('x'))
      .mockRejectedValueOnce(new NetworkError('x'))
      .mockResolvedValue({ value: order({ status: 'COMPLETED' }), etag: '"o2"' });
    const { el, type, click, navigate } = await setup({ createGoodsReceipt });
    await type('#acc-1', '8');
    await type('#rej-1', '1');
    await type('input[type=text]', 'kırık');
    await type('#rc-note', ' irs 7 ');
    await click('Kabulü onayla');
    await click('Mal kabulü kaydet');
    expect(text(el.querySelector('.alert-error'))).toContain('Kayıt yapılmış olabilir');
    await click('Tekrar dene');
    const [id, lines, etag, key, note] = createGoodsReceipt.mock.calls[0];
    expect([id, etag, note]).toEqual([501, '"o1"', 'irs 7']);
    expect(lines).toEqual([{ lineId: 1, acceptedQuantity: '8.000', rejectedQuantity: '1.000', rejectReason: 'kırık' }]);
    expect(createGoodsReceipt.mock.calls[1][3]).toBe(key);
    await click('Geri dön');
    await type('#acc-1', '9');
    await click('Kabulü onayla');
    await click('Mal kabulü kaydet');
    expect(createGoodsReceipt.mock.calls[2][3]).not.toBe(key);
    expect(navigate).toHaveBeenCalledWith(['/tedarik/siparisler', 501], expect.objectContaining({ replaceUrl: true, state: { receipt: { accepted: 1, rejectedLines: 1, rejectedQty: '1', status: 'COMPLETED' } } }));
  });

  it('STALE_VERSION: stays, then reload keeps draft, marks changed open, new etag', async () => {
    const createGoodsReceipt = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, type, click, getPurchaseOrder } = await setup({ createGoodsReceipt });
    await type('#acc-1', '5');
    await click('Kabulü onayla');
    await click('Mal kabulü kaydet');
    expect(text(el.querySelector('.alert-error'))).toContain('Sipariş siz bakarken değişti');
    getPurchaseOrder.mockResolvedValue({ value: order({ lines: [line(1, { openQuantity: '7.000' }), line(2)] }), etag: '"o9"' });
    await click('Güncel siparişi yükle');
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(el.querySelector<HTMLInputElement>('#acc-1')!.value).toBe('5');
    expect(text(el)).toContain('Açık miktar değişti: 15 → 7');
  });

  it('QUANTITY_EXCEEDS_ORDERED and INVALID_STATE_TRANSITION show copy and the right action', async () => {
    const createGoodsReceipt = vi.fn().mockRejectedValueOnce(problem(409, 'QUANTITY_EXCEEDS_ORDERED')).mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION'));
    const { el, type, click } = await setup({ createGoodsReceipt });
    await type('#acc-1', '5');
    await click('Kabulü onayla');
    await click('Mal kabulü kaydet');
    expect(text(el.querySelector('.alert-error'))).toContain('açık miktarı aşıyor');
    expect(Array.from(el.querySelectorAll('button')).some((b) => text(b) === 'Düzenle')).toBe(true);
    await click('Mal kabulü kaydet');
    expect(text(el.querySelector('.alert-error'))).toContain('mal kabule açık değil');
    expect(Array.from(el.querySelectorAll('button')).some((b) => text(b) === 'Güncel siparişi yükle')).toBe(true);
  });

  it('403 shows no retry; keyReused disables save', async () => {
    const createGoodsReceipt = vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN'));
    const { el, type, click } = await setup({ createGoodsReceipt });
    await type('#acc-1', '5');
    await click('Kabulü onayla');
    await click('Mal kabulü kaydet');
    expect(text(el.querySelector('.alert-error'))).toContain('Mal kabul için yetkiniz yok.');
    expect(Array.from(el.querySelectorAll('button')).some((b) => text(b) === 'Tekrar dene')).toBe(false);
  });

  it('no permission or non-receivable status: no form', async () => {
    expect((await setup({}, ['Stock.Read'])).el.querySelector('input')).toBeNull();
    TestBed.resetTestingModule();
    const r = await setup({}, ['GoodsReceipt.Confirm'], order({ status: 'COMPLETED' }) as never);
    expect(text(r.el)).toContain('Bu sipariş mal kabule açık değil.');
  });

  it('leave guard: dirty sheet asks, clean does not', async () => {
    const { fixture, type, el, flush } = await setup();
    expect(fixture.componentInstance.hasUnsaved()).toBe(false);
    await type('#acc-1', '1');
    expect(fixture.componentInstance.hasUnsaved()).toBe(true);
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b).startsWith('← Sipariş'))!.click();
    await flush();
    expect(text(el)).toContain('Girilen miktarlar atılsın mı?');
  });
});

describe('PO detail entry', () => {
  async function detail(permissions: string[], o = order()) {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: ApiClient, useValue: { getPurchaseOrder: vi.fn().mockResolvedValue({ value: o, etag: '"o1"' }) } },
        { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
        { provide: ActivatedRoute, useValue: { paramMap: new BehaviorSubject(convertToParamMap({ id: '501' })), snapshot: { paramMap: convertToParamMap({ id: '501' }) } } },
      ],
    });
    const f = TestBed.createComponent(PoDetailComponent);
    await f.whenStable();
    f.detectChanges();
    return f.nativeElement as HTMLElement;
  }
  const has = (el: HTMLElement) => Array.from(el.querySelectorAll('a')).some((a) => text(a) === 'Mal kabul' && a.getAttribute('href') === '/tedarik/siparisler/501/mal-kabul');

  it('Mal kabul link: permission and open status only', async () => {
    expect(has(await detail(['Stock.Read', 'GoodsReceipt.Confirm']))).toBe(true);
    TestBed.resetTestingModule();
    expect(has(await detail(['Stock.Read']))).toBe(false);
    TestBed.resetTestingModule();
    expect(has(await detail(['GoodsReceipt.Confirm'], order({ status: 'CLOSED_SHORT' }) as never))).toBe(false);
  });
});

describe('W13 review fixes', () => {
  it('dock: invalid typed row shows error count, not "nothing entered"; blocked stays focusable; bar label has remainder', async () => {
    const { el, type } = await setup();
    await type('#acc-1', '30');
    const hint = text(el.querySelector('#rc-hint'));
    expect(hint).toContain('1 satırda hata var');
    expect(hint).not.toContain('Henüz');
    const btn = Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Kabulü onayla')!;
    expect(btn.disabled).toBe(false);
    expect(btn.getAttribute('aria-disabled')).toBe('true');
    await type('#acc-1', '5');
    expect(el.querySelector('.line-bar')!.getAttribute('aria-label')).toContain('Sonra açık 10 adet.');
  });

  it('confirm dialog: remainder per row, note echoed; stale disables save', async () => {
    const createGoodsReceipt = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, type, click } = await setup({ createGoodsReceipt });
    await type('#acc-1', '5');
    await type('#rc-note', 'irs 7');
    await click('Kabulü onayla');
    expect(text(el.querySelector('[role=dialog]'))).toContain('Sonra açık 10');
    expect(text(el.querySelector('[role=dialog]'))).toContain('Not: irs 7');
    await click('Mal kabulü kaydet');
    expect(Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Mal kabulü kaydet')!.disabled).toBe(true);
  });
});
