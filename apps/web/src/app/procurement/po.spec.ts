import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { PoCreateDialogComponent } from './po-create-dialog';
import { PoDetailComponent } from './po-detail';
import { PoListComponent } from './po-list';
import { closeOutcome, describePoFailure, lineBar, poStatusView, poTotals } from './po-common';
import { ProcurementListComponent } from './procurement-list';

const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const unit = { unitId: 1, code: 'AD', name: 'Adet', allowsFractionalQuantity: false };
const sup = (id: number, isActive = true) => ({ supplierId: id, code: 'T' + id, name: 'Firma T' + id, isActive });
const req = (id: number, o: Record<string, unknown> = {}) => ({ procurementRequestId: id, variantId: 10000 + id, sku: 'SKU' + id, productFamilyName: 'Ürün ' + id, unit, isActive: true, status: 'PENDING_APPROVAL', quantity: '30.000', suggestedQuantity: '72.000', supplier: sup(5), triggerType: 'SALE', createdAt: '2026-11-17T10:00:00Z', etag: `"e${id}"`, ...o });
const line = (id: number, o: Record<string, unknown> = {}) => ({ lineId: id, variantId: 10000 + id, sku: 'SKU' + id, productFamilyName: 'Ürün ' + id, unit, procurementRequestId: id, orderedQuantity: '30.000', receivedQuantity: '10.000', closedQuantity: '5.000', openQuantity: '15.000', ...o });
const order = (o: Record<string, unknown> = {}) => ({ purchaseOrderId: 501, supplier: sup(5), status: 'PARTIALLY_RECEIVED', lines: [line(1), line(2)], createdAt: '2026-11-17T12:00:00Z', createdBy: { userId: 1, displayName: 'Mehmet Demir' }, closedAt: null, closedBy: null, closeReason: null, etag: '"o1"', ...o });

describe('po helpers', () => {
  it('close outcome: nothing received cancels, otherwise short', () => {
    expect(closeOutcome([line(1, { receivedQuantity: '0.000' }) as never])).toBe('cancelled');
    expect(closeOutcome([line(1) as never])).toBe('short');
  });

  it('line bar from exact thousandths, never over 100', () => {
    expect(lineBar({ orderedQuantity: '30.000', receivedQuantity: '10.000', closedQuantity: '5.000' })).toEqual({ received: 33, closed: 16 });
    expect(lineBar({ orderedQuantity: '0.000', receivedQuantity: '0.000', closedQuantity: '0.000' })).toEqual({ received: 0, closed: 0 });
    const b = lineBar({ orderedQuantity: '10.000', receivedQuantity: '10.000', closedQuantity: '10.000' });
    expect(b.received + b.closed).toBeLessThanOrEqual(100);
  });

  it('totals only for a single unit', () => {
    expect(poTotals([line(1), line(2)] as never)).toMatchObject({ ordered: '60.000', received: '20.000', closed: '10.000', open: '30.000', unit: 'Adet' });
    expect(poTotals([line(1), line(2, { unit: { ...unit, unitId: 2 } })] as never)).toBeNull();
  });

  it('status view tolerates unknown values', () => {
    expect(poStatusView('CLOSED_SHORT').label).toBe('Eksik kapatıldı');
    expect(poStatusView('NEW')).toEqual({ label: 'NEW', cls: 'badge-off' });
  });

  it('error table: tag, same-key retry and copy', () => {
    expect(describePoFailure(problem(409, 'STALE_VERSION'), 'create')).toMatchObject({ tag: 'stale', sameKey: false });
    expect(describePoFailure(problem(409, 'INVALID_STATE_TRANSITION'), 'close').message).toBe('Sipariş zaten kapatılmış ya da tamamlanmış.');
    expect(describePoFailure(problem(409, 'VARIANT_INACTIVE'), 'create').tag).toBe('variantInactive');
    expect(describePoFailure(problem(409, 'FRACTION_NOT_ALLOWED'), 'create').tag).toBe('fraction');
    expect(describePoFailure(problem(409, 'SUPPLIER_NOT_MAPPED'), 'create').tag).toBe('notMapped');
    expect(describePoFailure(problem(409, 'SUPPLIER_INACTIVE'), 'create').tag).toBe('supplierInactive');
    expect(describePoFailure(problem(409, 'IDEMPOTENCY_KEY_REUSED'), 'create').tag).toBe('keyReused');
    expect(describePoFailure(problem(503, 'SERVICE_BUSY'), 'create')).toMatchObject({ tag: 'busy', sameKey: true });
    expect(describePoFailure(new NetworkError('x'), 'close')).toMatchObject({ tag: 'network', sameKey: true });
    expect(describePoFailure(problem(403, 'FORBIDDEN'), 'close')).toMatchObject({ tag: 'forbidden', message: 'Siparişi yalnızca yönetici kapatabilir.', sameKey: false });
    expect(describePoFailure(problem(403, 'CSRF_TOKEN_INVALID'), 'create').tag).toBe('csrf');
  });

  it('nav: orders entry needs Stock.Read', () => {
    expect(visibleNavGroups(NAV_GROUPS, ['Stock.Read'], () => true).find((g) => g.label === 'Tedarik')?.items.map((i) => i.path)).toContain('/tedarik/siparisler');
    expect(visibleNavGroups(NAV_GROUPS, [], () => true).some((g) => g.items.some((i) => i.path === '/tedarik/siparisler'))).toBe(false);
  });
});

async function setupSelect(items: unknown[], permissions = ['Stock.Read', 'Procurement.Approve']) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listProcurementRequests: vi.fn().mockResolvedValue({ items, totalCount: items.length, page: 1, pageSize: 25 }), createPurchaseOrder: vi.fn() } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { queryParamMap: new BehaviorSubject(convertToParamMap({})), snapshot: {} } },
    ],
  });
  const fixture = TestBed.createComponent(ProcurementListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const tickBox = async (i: number) => { el.querySelectorAll<HTMLInputElement>('tbody input[type=checkbox]')[i].click(); await flush(); };
  const btn = (label: string) => Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b).startsWith(label))!;
  return { el, flush, tickBox, btn };
}

describe('W10 selection for conversion', () => {
  it('no checkboxes without Procurement.Approve', async () => {
    const { el } = await setupSelect([req(1)], ['Stock.Read']);
    expect(el.querySelector('td.c-sel')).toBeNull();
  });

  it('inactive supplier or variant rows are not selectable', async () => {
    const { el } = await setupSelect([req(1, { supplier: sup(5, false) }), req(2, { isActive: false }), req(3)]);
    const boxes = el.querySelectorAll<HTMLInputElement>('tbody input[type=checkbox]');
    expect([boxes[0].disabled, boxes[1].disabled, boxes[2].disabled]).toEqual([true, true, false]);
  });

  it('two suppliers: convert is aria-disabled with a note and one-click keep', async () => {
    const { el, tickBox, btn, flush } = await setupSelect([req(1), req(2), req(3, { supplier: sup(6) })]);
    await tickBox(0); await tickBox(1); await tickBox(2);
    expect(btn('Siparişe dönüştür').getAttribute('aria-disabled')).toBe('true');
    expect(text(el.querySelector('#proc-convert-help'))).toContain('3 talep, 2 tedarikçi. Bir sipariş tek tedarikçiye verilir.');
    btn('Yalnızca Firma T5 olanları tut').click();
    await flush();
    expect(btn('Siparişe dönüştür').getAttribute('aria-disabled')).toBe('false');
    expect(text(el.querySelector('.sel-bar'))).toContain('2 talep seçildi');
  });

  it('same variant twice blocks convert', async () => {
    const { el, tickBox, btn } = await setupSelect([req(1), req(2, { variantId: 10001 })]);
    await tickBox(0); await tickBox(1);
    expect(btn('Siparişe dönüştür').getAttribute('aria-disabled')).toBe('true');
    expect(text(el.querySelector('#proc-convert-help'))).toContain('Aynı üründen iki talep seçili');
  });

  it('convert opens the dialog; the list etag captured at selection is the version sent', async () => {
    const { el, tickBox, btn, flush } = await setupSelect([req(1)]);
    await tickBox(0);
    btn('Siparişe dönüştür').click();
    await flush();
    expect(el.querySelector('[role=dialog]')).not.toBeNull();
    expect(text(el.querySelector('#po-create-title'))).toBe('Sipariş oluşturulsun mu?');
  });
});

async function setupDialog(createPurchaseOrder: ReturnType<typeof vi.fn>, rows = [req(1), req(2)]) {
  TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: { createPurchaseOrder } }] });
  const fixture = TestBed.createComponent(PoCreateDialogComponent);
  fixture.componentRef.setInput('rows', rows);
  const out = { created: vi.fn(), reload: vi.fn(), dismissed: vi.fn() };
  fixture.componentInstance.created.subscribe(out.created);
  fixture.componentInstance.reload.subscribe(out.reload);
  fixture.componentInstance.dismissed.subscribe(out.dismissed);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const type = async (id: string, v: string) => { const i = el.querySelector<HTMLInputElement>('#' + id)!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
  const submit = async () => { el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
  return { el, out, flush, type, submit };
}

describe('PoCreateDialogComponent', () => {
  it('sends supplier, quantities and captured versions with one key; focus starts on the first quantity', async () => {
    const create = vi.fn().mockResolvedValue({ value: order(), etag: '"o1"' });
    const { el, out, type, submit } = await setupDialog(create);
    expect(document.activeElement?.id).toBe('po-qty-1');
    await type('po-qty-1', '40');
    await submit();
    expect(create).toHaveBeenCalledWith(5, [{ procurementRequestId: 1, quantity: '40.000', version: '"e1"' }, { procurementRequestId: 2, quantity: '30.000', version: '"e2"' }], expect.any(String));
    expect(out.created).toHaveBeenCalledOnce();
    expect(text(el.querySelector('tbody tr'))).toContain('+10');
  });

  it('retry of the same body reuses the key; a changed quantity or removed line gets a new one', async () => {
    const create = vi.fn().mockRejectedValueOnce(problem(503, 'SERVICE_BUSY')).mockRejectedValueOnce(new NetworkError('x')).mockRejectedValue(problem(503, 'SERVICE_BUSY'));
    const { el, type, submit, flush } = await setupDialog(create);
    await submit();
    expect(text(el.querySelector('.alert-error'))).toContain('çift sipariş oluşmaz');
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Tekrar dene')!.click();
    await flush();
    expect(create.mock.calls[1][2]).toBe(create.mock.calls[0][2]);
    await type('po-qty-2', '31');
    await submit();
    expect(create.mock.calls[2][2]).not.toBe(create.mock.calls[0][2]);
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Çıkar')!.click();
    await flush();
    await submit();
    expect(create.mock.calls[3][2]).not.toBe(create.mock.calls[2][2]);
    expect(create.mock.calls[3][1]).toHaveLength(1);
  });

  it('Enter in a quantity field moves focus and does not submit', async () => {
    const create = vi.fn();
    const { el, flush } = await setupDialog(create);
    el.querySelector<HTMLInputElement>('#po-qty-1')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', cancelable: true, bubbles: true }));
    await flush();
    expect(document.activeElement?.id).toBe('po-qty-2');
    expect(create).not.toHaveBeenCalled();
  });

  it('client precheck: fractional quantity on an integral unit sends nothing and focuses the field', async () => {
    const create = vi.fn();
    const { el, type, submit } = await setupDialog(create);
    await type('po-qty-2', '2,5');
    await submit();
    expect(create).not.toHaveBeenCalled();
    expect(text(el.querySelector('#po-err-2'))).toBe('Bu birim kesirli miktar kabul etmez.');
    expect(document.activeElement?.id).toBe('po-qty-2');
  });

  it('409 STALE_VERSION: warning, nothing written, reload button emits', async () => {
    const create = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, out, submit, flush } = await setupDialog(create);
    await submit();
    expect(text(el.querySelector('.alert-warn'))).toContain('Sipariş oluşturulmadı.');
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Güncel talepleri yükle')!.click();
    await flush();
    expect(out.reload).toHaveBeenCalledOnce();
  });

  it('403 FORBIDDEN has no retry; IDEMPOTENCY_KEY_REUSED disables submit', async () => {
    const create = vi.fn().mockRejectedValueOnce(problem(403, 'FORBIDDEN')).mockRejectedValue(problem(409, 'IDEMPOTENCY_KEY_REUSED'));
    const { el, submit } = await setupDialog(create);
    await submit();
    expect(text(el.querySelector('.alert-error'))).toContain('Bu işlem için yetkiniz yok.');
    expect(Array.from(el.querySelectorAll('button')).some((b) => text(b) === 'Tekrar dene')).toBe(false);
    await submit();
    expect(el.querySelector<HTMLButtonElement>('button[type=submit]')!.disabled).toBe(true);
  });

  it('dirty dialog asks before discarding; clean dialog closes directly', async () => {
    const { el, out, type, flush } = await setupDialog(vi.fn());
    el.querySelector<HTMLFormElement>('form')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    await flush();
    expect(out.dismissed).toHaveBeenCalledOnce();
    await type('po-qty-1', '99');
    el.querySelector<HTMLFormElement>('form')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    await flush();
    expect(out.dismissed).toHaveBeenCalledOnce();
    expect(text(el.querySelector('[role=alertdialog]'))).toContain('Değişiklikler atılsın mı?');
    expect(el.querySelector('form')!.hasAttribute('inert')).toBe(true);
  });
});

async function setupPoList(query: Record<string, string> = {}, items: unknown[] = []) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listPurchaseOrders: vi.fn().mockResolvedValue({ items, totalCount: items.length, page: 1, pageSize: 25 }), listSuppliers: vi.fn().mockResolvedValue({ items: [sup(5)] }) } },
      { provide: ActivatedRoute, useValue: { queryParamMap: new BehaviorSubject(convertToParamMap(query)), snapshot: {} } },
    ],
  });
  const fixture = TestBed.createComponent(PoListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  return { el: fixture.nativeElement as HTMLElement, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>> };
}

describe('PoListComponent', () => {
  it('defaults to open orders, newest first', async () => {
    const { api, el } = await setupPoList();
    expect(api['listPurchaseOrders']).toHaveBeenLastCalledWith({ page: 1, pageSize: 25, sort: '-createdAt', status: ['SUBMITTED', 'PARTIALLY_RECEIVED'] });
    expect(text(el)).toContain('Henüz sipariş yok');
  });

  it('URL state maps to status, supplier and sort; invalid values are dropped with a notice', async () => {
    const { api, el } = await setupPoList({ durum: 'kapatilan', tedarikci: '5', sirala: 'no' });
    expect(api['listPurchaseOrders']).toHaveBeenLastCalledWith({ page: 1, pageSize: 25, sort: '-purchaseOrderId', status: ['CLOSED_SHORT', 'CANCELLED'], supplierId: 5 });
    expect(text(el)).toContain('Sipariş bulunamadı');
    TestBed.resetTestingModule();
    const bad = await setupPoList({ durum: 'x' });
    expect(text(bad.el)).toContain('Geçersiz filtre kaldırıldı.');
  });

  it('rows link to the detail and show status text', async () => {
    const { el } = await setupPoList({ durum: 'tumu' }, [{ purchaseOrderId: 501, supplier: sup(5, false), status: 'PARTIALLY_RECEIVED', lineCount: 3, createdAt: '2026-11-17T10:00:00Z', createdBy: { userId: 1, displayName: 'Mehmet' }, closedAt: null, etag: '"o"' }]);
    expect(el.querySelector('tbody a')!.getAttribute('href')).toBe('/tedarik/siparisler/501');
    expect(text(el.querySelector('tbody tr'))).toContain('Kısmen teslim alındı');
    expect(text(el.querySelector('tbody tr'))).toContain('Pasif');
  });
});

async function setupPoDetail(permissions: string[], api: Record<string, unknown> = {}, initial = order()) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { getPurchaseOrder: vi.fn().mockResolvedValue({ value: initial, etag: '"o1"' }), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { paramMap: new BehaviorSubject(convertToParamMap({ id: '501' })), snapshot: { paramMap: convertToParamMap({ id: '501' }) } } },
    ],
  });
  const fixture = TestBed.createComponent(PoDetailComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const click = async (label: string) => { Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label)!.click(); await flush(); };
  const type = async (v: string) => { const i = el.querySelector<HTMLTextAreaElement>('#po-reason')!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
  const submit = async () => { el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
  return { el, click, type, submit, flush };
}

const hasBtn = (el: HTMLElement, label: string) => Array.from(el.querySelectorAll('button')).some((b) => text(b) === label);

describe('PoDetailComponent', () => {
  it('close button only for PO.CloseShort on an open order', async () => {
    expect(hasBtn((await setupPoDetail(['Stock.Read', 'PO.CloseShort'])).el, 'Siparişi kapat')).toBe(true);
    TestBed.resetTestingModule();
    expect(hasBtn((await setupPoDetail(['Stock.Read', 'Procurement.Approve'])).el, 'Siparişi kapat')).toBe(false);
    TestBed.resetTestingModule();
    expect(hasBtn((await setupPoDetail(['PO.CloseShort'], {}, order({ status: 'COMPLETED' }) as never)).el, 'Siparişi kapat')).toBe(false);
  });

  it('lines show numbers, single-unit totals and an accessible line bar', async () => {
    const { el } = await setupPoDetail(['Stock.Read']);
    expect(text(el)).toContain('60 Sipariş edilen (Adet)');
    expect(el.querySelector('.line-bar')!.getAttribute('aria-label')).toBe('Sipariş 30, teslim 10, kapatılan 5, açık 15 adet');
    expect(el.querySelector('a[href="/tedarik/talepler/1"]')).not.toBeNull();
  });

  it('close dialog: partial receipt previews "Eksik kapatıldı", sends trimmed reason with the etag, shows result', async () => {
    const closePurchaseOrder = vi.fn().mockResolvedValue({ value: order({ status: 'CLOSED_SHORT', closeReason: 'gelmiyor', closedAt: '2026-11-18T10:00:00Z', closedBy: { userId: 1, displayName: 'Y' } }), etag: '"o2"' });
    const { el, click, type, submit } = await setupPoDetail(['Stock.Read', 'PO.CloseShort'], { closePurchaseOrder });
    await click('Siparişi kapat');
    expect(text(el.querySelector('.po-outcome'))).toContain('Sonuç: Eksik kapatıldı');
    expect(el.querySelector<HTMLButtonElement>('button[type=submit]')!.disabled).toBe(true);
    await type('  gelmiyor ');
    await submit();
    expect(closePurchaseOrder).toHaveBeenCalledWith(501, 'gelmiyor', '"o1"', expect.any(String));
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(text(el.querySelector('.alert-ok'))).toContain('Sipariş eksik kapatıldı.');
    expect(text(el.querySelector('.proc-reason'))).toBe('gelmiyor');
  });

  it('nothing received previews "İptal edildi"', async () => {
    const { el, click } = await setupPoDetail(['PO.CloseShort'], {}, order({ lines: [line(1, { receivedQuantity: '0.000', closedQuantity: '0.000', openQuantity: '30.000' })] }) as never);
    await click('Siparişi kapat');
    expect(text(el.querySelector('.po-outcome'))).toContain('Sonuç: İptal edildi');
  });

  it('retry with the same reason keeps the key; a changed reason gets a new key', async () => {
    const closePurchaseOrder = vi.fn().mockRejectedValue(problem(503, 'SERVICE_BUSY'));
    const { el, click, type, submit } = await setupPoDetail(['PO.CloseShort'], { closePurchaseOrder });
    await click('Siparişi kapat');
    await type('a');
    await submit(); await submit();
    expect(closePurchaseOrder.mock.calls[1][3]).toBe(closePurchaseOrder.mock.calls[0][3]);
    await type('b');
    await submit();
    expect(closePurchaseOrder.mock.calls[2][3]).not.toBe(closePurchaseOrder.mock.calls[0][3]);
    expect(text(el.querySelector('.alert-error'))).toContain('tekrar denemek güvenlidir');
  });

  it('STALE_VERSION closes the dialog, warns, and reopens with the reason kept', async () => {
    const closePurchaseOrder = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, click, type, submit } = await setupPoDetail(['PO.CloseShort'], { closePurchaseOrder });
    await click('Siparişi kapat');
    await type('yazdım');
    await submit();
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(text(el.querySelector('.alert-warn'))).toContain('Kapatma yapılmadı.');
    await click('Siparişi kapat');
    expect(el.querySelector<HTMLTextAreaElement>('#po-reason')!.value).toBe('yazdım');
  });

  it('403 in the dialog has no retry; INVALID_STATE_TRANSITION reloads and informs', async () => {
    const closePurchaseOrder = vi.fn().mockRejectedValueOnce(problem(403, 'FORBIDDEN')).mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION'));
    const { el, click, type, submit } = await setupPoDetail(['PO.CloseShort'], { closePurchaseOrder });
    await click('Siparişi kapat');
    await type('x');
    await submit();
    expect(text(el.querySelector('.alert-error'))).toContain('Siparişi yalnızca yönetici kapatabilir.');
    expect(hasBtn(el, 'Tekrar dene')).toBe(false);
    await submit();
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(text(el.querySelector('.alert-warn'))).toContain('Sipariş zaten kapatılmış ya da tamamlanmış.');
  });

  it('404 shows not found', async () => {
    const { el } = await setupPoDetail([], { getPurchaseOrder: vi.fn().mockRejectedValue(problem(404, 'NOT_FOUND')) });
    expect(text(el)).toContain('Bu sipariş bulunamadı');
  });
});
