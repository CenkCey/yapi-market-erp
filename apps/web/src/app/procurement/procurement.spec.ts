import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { ProcurementDetailComponent } from './procurement-detail';
import { ProcurementListComponent } from './procurement-list';
import { bridgeOf, describeProcurementFailure, eventText, formulaLine, parseOrderQuantity, quantityDelta, statusView, triggerLabel } from './procurement-common';

const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const unit = { unitId: 1, code: 'AD', name: 'Adet', allowsFractionalQuantity: false };
const sup = (id: number, isActive = true) => ({ supplierId: id, code: 'T' + id, name: 'Firma T' + id, isActive });
const need = (o: Record<string, string | null> = {}) => ({ onHand: '140.000', reserved: '32.000', committed: '20.000', incoming: '0.000', projected: '88.000', warehouseMinimum: '100.000', targetStock: '160.000', ...o });
const item = (id: number, o: Record<string, unknown> = {}) => ({ procurementRequestId: id, variantId: 10000 + id, sku: 'SKU' + id, productFamilyName: 'Ürün ' + id, unit, isActive: true, status: 'PENDING_APPROVAL', quantity: '30.000', suggestedQuantity: '72.000', supplier: sup(5), triggerType: 'SALE', createdAt: '2026-11-17T10:00:00Z', ...o });
const detail = (o: Record<string, unknown> = {}) => ({ ...item(9), triggerReferenceId: null, projectedAtTrigger: '88.000', minimumAtTrigger: '100.000', need: need(), convertedAt: null, convertedBy: null, rejectedAt: null, rejectedBy: null, rejectReason: null, events: [{ eventId: 1, type: 'CREATED', oldQuantity: null, newQuantity: '30.000', oldSupplier: null, newSupplier: null, reason: null, purchaseOrderId: null, actor: null, occurredAt: '2026-11-17T10:00:00Z' }], ...o });

describe('procurement helpers', () => {
  it('delta pill: same, plus, minus, none', () => {
    expect(quantityDelta('72.000', '72.000').kind).toBe('same');
    expect(quantityDelta('78.000', '72.000').text).toBe('Öneri 72 · +6');
    expect(quantityDelta('68.500', '72.000').text).toBe('Öneri 72 · −3,5');
    expect(quantityDelta('10.000', '0.000')).toEqual({ kind: 'none', text: 'Öneri yok' });
  });

  it('order quantity precheck: fraction rule per unit, zero, size, comma', () => {
    expect(parseOrderQuantity('0', false).error).toBe("Miktar 0'dan büyük olmalı.");
    expect(parseOrderQuantity('2,5', false).error).toBe('Bu birim kesirli miktar kabul etmez.');
    expect(parseOrderQuantity('2,5', true).value).toBe('2.500');
    expect(parseOrderQuantity('1,2345', true).error).toBe('En fazla 3 ondalık girin.');
    expect(parseOrderQuantity('1234567890', false).error).toBe('Miktar çok büyük.');
    expect(parseOrderQuantity('30', false).value).toBe('30.000');
  });

  it('bridge: states, ticks, ghost and negative projected', () => {
    const ok = bridgeOf(need(), '72.000');
    expect(ok.state).toBe('warn');
    expect(ok.rows.map((r) => r.key)).toEqual(['onHand', 'reserved', 'committed', 'incoming', 'projected']);
    expect(ok.minX).not.toBeNull();
    expect(ok.targetX).not.toBeNull();
    expect(ok.ghost).not.toBeNull();
    expect(ok.overshoot).toBeNull();
    expect(bridgeOf(need(), '100.000').overshoot).toBe('28');
    expect(bridgeOf(need({ projected: '120.000' }), null).state).toBe('ok');
    const neg = bridgeOf(need({ projected: '-4.000', onHand: '10.000', reserved: '8.000', committed: '6.000' }), null);
    expect(neg.state).toBe('err');
    expect(neg.zeroX).toBeGreaterThan(0);
    expect(neg.rows[4].value).toBe('−4');
    const none = bridgeOf(need({ warehouseMinimum: null, targetStock: null }), null);
    expect(none.state).toBe('unknown');
    expect(none.minX).toBeNull();
    expect(none.targetX).toBeNull();
    expect(bridgeOf(need({ onHand: '0.000', reserved: '0.000', committed: '0.000', projected: '0.000', warehouseMinimum: null, targetStock: null }), null).rows).toHaveLength(5);
  });

  it('formula line variants', () => {
    expect(formulaLine(need(), '72.000')).toBe('Öneri = hedef 160 − öngörülen 88 = 72');
    expect(formulaLine(need({ targetStock: null }), '0.000')).toBe('Hedef stok tanımlı değil, öneri 0.');
    expect(formulaLine(need({ projected: '200.000' }), '0.000')).toBe('Öngörülen stok hedefin üzerinde, öneri 0.');
  });

  it('unknown status, trigger and event type are tolerated', () => {
    expect(statusView('NEW_STATE')).toEqual({ label: 'NEW_STATE', cls: 'badge-off' });
    expect(triggerLabel('FUTURE')).toBe('Diğer');
    expect(eventText({ type: 'FUTURE' } as never)).toBe('Olay');
    expect(eventText({ type: 'REJECTED', reason: 'x' } as never)).toBe('Talep reddedildi: x');
  });

  it('failure mapping for procurement codes', () => {
    expect(describeProcurementFailure(problem(409, 'SUPPLIER_NOT_MAPPED')).pconflict).toBe('notMapped');
    expect(describeProcurementFailure(problem(409, 'SUPPLIER_INACTIVE')).pconflict).toBe('inactive');
    expect(describeProcurementFailure(problem(409, 'FRACTION_NOT_ALLOWED')).pconflict).toBe('fraction');
    expect(describeProcurementFailure(problem(409, 'INVALID_STATE_TRANSITION')).pconflict).toBe('invalidState');
    expect(describeProcurementFailure(problem(409, 'STALE_VERSION')).pconflict).toBe('stale');
    expect(describeProcurementFailure(problem(428, 'PRECONDITION_REQUIRED')).pconflict).toBe('stale');
    expect(describeProcurementFailure(new NetworkError('x')).message).toContain('Bağlantı koptu');
  });

  it('nav lists the inbox with Stock.Read first in Tedarik', () => {
    const groups = visibleNavGroups(NAV_GROUPS, ['Stock.Read'], () => true);
    expect(groups.find((g) => g.label === 'Tedarik')?.items[0].path).toBe('/tedarik/talepler');
    expect(visibleNavGroups(NAV_GROUPS, [], () => true).some((g) => g.items.some((i) => i.path === '/tedarik/talepler'))).toBe(false);
  });
});

async function setupList(items: unknown[], query: Record<string, string> = {}, permissions = ['Stock.Read', 'Procurement.Approve'], apiExtra: Record<string, unknown> = {}) {
  const params = new BehaviorSubject(convertToParamMap(query));
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listProcurementRequests: vi.fn().mockResolvedValue({ items, totalCount: items.length, page: 1, pageSize: 25 }), ...apiExtra } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { queryParamMap: params, snapshot: {} } },
    ],
  });
  const fixture = TestBed.createComponent(ProcurementListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  return { el: fixture.nativeElement as HTMLElement, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>>, flush };
}

describe('ProcurementListComponent', () => {
  it('default lane loads PENDING_APPROVAL sorted newest first, select column, convert enabled', async () => {
    const { el, api } = await setupList([item(1), item(2, { supplier: null })]);
    expect(api['listProcurementRequests']).toHaveBeenLastCalledWith({ page: 1, pageSize: 25, sort: '-createdAt', status: ['PENDING_APPROVAL'] });
    expect(el.querySelectorAll('tbody tr')).toHaveLength(2);
    const boxes = el.querySelectorAll<HTMLInputElement>('tbody input[type=checkbox]');
    expect(boxes[0].disabled).toBe(false);
    expect(boxes[1].disabled).toBe(true);
    expect(boxes[1].getAttribute('aria-describedby')).toBe('proc-sel-hint');
    expect(text(el.querySelector('tbody tr:nth-child(2)'))).toContain('Tedarikçi seçilmedi');
    expect(text(el.querySelector('tbody tr'))).toContain('Öneri 72 · −42');
    boxes[0].click();
    await Promise.resolve();
    const convert = Array.from(el.querySelectorAll('button')).find((b) => text(b).startsWith('Siparişe dönüştür'))!;
    expect(convert.getAttribute('aria-disabled')).toBe('false');
    expect(text(convert)).not.toContain('Yakında');
  });

  it('lane and query params map to repeatable status, sort and variantId; no select column outside Bekleyen', async () => {
    const { el, api } = await setupList([item(1, { status: 'REJECTED' })], { durum: 'tumu', sirala: 'eski', urun: '10001' });
    expect(api['listProcurementRequests']).toHaveBeenLastCalledWith({ page: 1, pageSize: 25, sort: 'createdAt', variantId: 10001 });
    expect(el.querySelector('td.c-sel')).toBeNull();
    expect(text(el)).toContain('Reddedildi');
  });

  it('invalid params are dropped with a notice', async () => {
    const { el, api } = await setupList([], { durum: 'x', sayfa: '0' });
    expect(text(el)).toContain('Geçersiz filtre kaldırıldı.');
    expect(api['listProcurementRequests']).toHaveBeenLastCalledWith({ page: 1, pageSize: 25, sort: '-createdAt', status: ['PENDING_APPROVAL'] });
    expect(text(el)).toContain('Bekleyen talep yok');
  });

  it('error state offers retry', async () => {
    const { el, api, flush } = await setupList([]);
    api['listProcurementRequests'].mockRejectedValueOnce(problem(500, 'X'));
    el.querySelector<HTMLButtonElement>('button[aria-label="Listeyi yenile"]')!.click();
    await flush();
    expect(text(el.querySelector('.alert-error'))).toContain('Talepler yüklenemedi.');
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Tekrar dene')!.click();
    await flush();
    expect(el.querySelector('.alert-error')).toBeNull();
  });
});

async function setupDetail(permissions: string[], api: Record<string, unknown> = {}, initial = detail()) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      {
        provide: ApiClient,
        useValue: {
          getProcurementRequest: vi.fn().mockResolvedValue({ value: initial, etag: '"p1"' }),
          getVariantSuppliers: vi.fn().mockResolvedValue({ value: { items: [{ supplier: sup(5), isDefault: true }, { supplier: sup(6), isDefault: false }, { supplier: sup(7, false), isDefault: false }] }, etag: '"v1"' }),
          ...api,
        },
      },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { paramMap: new BehaviorSubject(convertToParamMap({ id: '9' })), snapshot: { paramMap: convertToParamMap({ id: '9' }) } } },
    ],
  });
  const fixture = TestBed.createComponent(ProcurementDetailComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const type = async (sel: string, v: string) => {
    const i = el.querySelector<HTMLInputElement | HTMLTextAreaElement>(sel)!;
    i.value = v;
    i.dispatchEvent(new Event('input'));
    await flush();
  };
  const choose = async (v: string) => {
    const s = el.querySelector<HTMLSelectElement>('#proc-supplier')!;
    s.value = v;
    s.dispatchEvent(new Event('change'));
    await flush();
  };
  const submit = async () => { el.querySelector('form.proc-order')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
  const click = async (label: string) => {
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label || text(b).startsWith(label))!.click();
    await flush();
  };
  return { el, cmp: fixture.componentInstance, type, choose, submit, click, flush, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>> };
}

const APPROVE = ['Stock.Read', 'Catalog.Read', 'Procurement.Approve'];

describe('ProcurementDetailComponent', () => {
  it('read-only role: values as text, no inputs, no foot, bridge present', async () => {
    const { el } = await setupDetail(['Stock.Read']);
    expect(el.querySelector('#proc-qty')).toBeNull();
    expect(el.querySelector('#proc-supplier')).toBeNull();
    expect(el.querySelector('.proc-foot')).toBeNull();
    expect(text(el)).toContain('Depo dengesi');
    expect(text(el.querySelector('.need-bridge'))).toContain('Öngörülen');
  });

  it('closed request: banner with who, when and reason; no editing', async () => {
    const { el } = await setupDetail(APPROVE, {}, detail({ status: 'REJECTED', rejectedAt: '2026-11-17T11:00:00Z', rejectedBy: { userId: 1, displayName: 'Ayşe' }, rejectReason: 'Stok yeterli' }));
    expect(text(el)).toContain('Reddedildi');
    expect(text(el)).toContain('Ayşe');
    expect(text(el)).toContain('Stok yeterli');
    expect(el.querySelector('#proc-qty')).toBeNull();
    expect(el.querySelector('.proc-foot')).toBeNull();
    expect(text(el)).toContain('Depo dengesi (şu an)');
  });

  it('supplier options: inactive disabled, default marked; convert in the panel opens the order dialog', async () => {
    const { el, api, flush } = await setupDetail(APPROVE);
    expect(api['getVariantSuppliers']).toHaveBeenCalledWith(10009);
    const opts = Array.from(el.querySelectorAll<HTMLOptionElement>('#proc-supplier option'));
    expect(opts.map((o) => text(o))).toEqual(['Seçilmedi', 'Firma T5 · T5 · varsayılan', 'Firma T6 · T6', 'Firma T7 · T7 · pasif']);
    expect(opts[3].disabled).toBe(true);
    const convert = Array.from(el.querySelectorAll('button')).find((b) => text(b).startsWith('Siparişe dönüştür'))!;
    expect(convert.getAttribute('aria-disabled')).toBe('false');
    convert.click();
    await flush();
    expect(text(el.querySelector('#po-create-title'))).toBe('Sipariş oluşturulsun mu?');
  });

  it('Öneriyi kullan fills the input; typed value is not overwritten by itself', async () => {
    const { el, type, click } = await setupDetail(APPROVE);
    expect(text(el.querySelector('#proc-qty-help'))).toContain('Öneriyi kullan: 72');
    await type('#proc-qty', '40');
    expect(el.querySelector<HTMLInputElement>('#proc-qty')!.value).toBe('40');
    await click('Öneriyi kullan');
    expect(el.querySelector<HTMLInputElement>('#proc-qty')!.value).toBe('72');
    expect(el.querySelector('#proc-qty-help button')).toBeNull();
  });

  it('save chains ETags: quantity first, then supplier; nothing when clean', async () => {
    const changeProcurementQuantity = vi.fn().mockResolvedValue({ value: detail({ quantity: '40.000' }), etag: '"p2"' });
    const changeProcurementSupplier = vi.fn().mockResolvedValue({ value: detail({ quantity: '40.000', supplier: sup(6) }), etag: '"p3"' });
    const { el, type, choose, submit, api } = await setupDetail(APPROVE, { changeProcurementQuantity, changeProcurementSupplier });
    await submit();
    expect(changeProcurementQuantity).not.toHaveBeenCalled();
    await type('#proc-qty', '40');
    await choose('6');
    await submit();
    expect(changeProcurementQuantity).toHaveBeenCalledWith(9, '40.000', '"p1"');
    expect(changeProcurementSupplier).toHaveBeenCalledWith(9, 6, '"p2"');
    expect(text(el)).toContain('Talep güncellendi.');
    expect(api['getProcurementRequest']).toHaveBeenCalledTimes(1);
  });

  it('partial failure: quantity saved, supplier error shown and typed choice kept', async () => {
    const changeProcurementQuantity = vi.fn().mockResolvedValue({ value: detail({ quantity: '40.000' }), etag: '"p2"' });
    const changeProcurementSupplier = vi.fn().mockRejectedValue(problem(409, 'SUPPLIER_INACTIVE'));
    const { el, cmp, type, choose, submit, api } = await setupDetail(APPROVE, { changeProcurementQuantity, changeProcurementSupplier });
    await type('#proc-qty', '40');
    await choose('6');
    await submit();
    expect(changeProcurementQuantity).toHaveBeenCalledTimes(1);
    expect(text(el.querySelector('#proc-sup-err'))).toBe('Bu tedarikçi pasif, seçilemez.');
    expect(api['getVariantSuppliers']).toHaveBeenCalledTimes(2);
    expect((cmp as unknown as { qtyDirty(): boolean }).qtyDirty()).toBe(false);
  });

  it('409 STALE_VERSION shows the conflict alert; "Güncel hali yükle" refetches and drops typing', async () => {
    const changeProcurementQuantity = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, type, submit, click, api } = await setupDetail(APPROVE, { changeProcurementQuantity });
    await type('#proc-qty', '40');
    await submit();
    expect(text(el.querySelector('.alert-warn[role=alert]'))).toContain('Talep siz düzenlerken değişti.');
    api['getProcurementRequest'].mockResolvedValue({ value: detail({ quantity: '31.000' }), etag: '"p9"' });
    await click('Güncel hali yükle');
    expect(el.querySelector<HTMLInputElement>('#proc-qty')!.value).toBe('31');
    expect(el.querySelector('.alert-warn[role=alert]')).toBeNull();
  });

  it('"Yazdıklarımı koru" keeps the typed quantity over fresh data', async () => {
    const changeProcurementQuantity = vi.fn().mockRejectedValue(problem(428, 'PRECONDITION_REQUIRED'));
    const { el, type, submit, click, api } = await setupDetail(APPROVE, { changeProcurementQuantity });
    await type('#proc-qty', '40');
    await submit();
    api['getProcurementRequest'].mockResolvedValue({ value: detail({ quantity: '31.000' }), etag: '"p9"' });
    await click('Yazdıklarımı koru');
    expect(el.querySelector<HTMLInputElement>('#proc-qty')!.value).toBe('40');
  });

  it('INVALID_STATE_TRANSITION reloads into the closed banner and drops edits', async () => {
    const changeProcurementQuantity = vi.fn().mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION'));
    const { el, type, submit, api } = await setupDetail(APPROVE, { changeProcurementQuantity });
    await type('#proc-qty', '40');
    api['getProcurementRequest'].mockResolvedValue({ value: detail({ status: 'REJECTED', rejectedBy: { userId: 2, displayName: 'Mehmet' }, rejectReason: 'başka' }), etag: '"p5"' });
    await submit();
    expect(text(el)).toContain('Bu talep artık beklemede değil.');
    expect(text(el)).toContain('Mehmet');
    expect(el.querySelector('#proc-qty')).toBeNull();
  });

  it('FRACTION_NOT_ALLOWED shows under Miktar; SUPPLIER_NOT_MAPPED under Tedarikçi and resets the choice', async () => {
    const changeProcurementQuantity = vi.fn().mockRejectedValue(problem(409, 'FRACTION_NOT_ALLOWED'));
    const changeProcurementSupplier = vi.fn().mockRejectedValue(problem(409, 'SUPPLIER_NOT_MAPPED'));
    const a = await setupDetail(APPROVE, { changeProcurementQuantity, changeProcurementSupplier });
    await a.type('#proc-qty', '40');
    await a.submit();
    expect(text(a.el.querySelector('#proc-qty-err'))).toBe('Bu birim kesirli miktar kabul etmez. Tam sayı girin.');
    await a.type('#proc-qty', '30');
    await a.choose('6');
    await a.submit();
    expect(text(a.el.querySelector('#proc-sup-err'))).toBe('Bu tedarikçi artık bu ürüne bağlı değil.');
    expect(a.el.querySelector<HTMLSelectElement>('#proc-supplier')!.value).toBe('5');
  });

  it('local precheck blocks fractions on integral units without calling the API', async () => {
    const changeProcurementQuantity = vi.fn();
    const { el, type, submit } = await setupDetail(APPROVE, { changeProcurementQuantity });
    await type('#proc-qty', '2,5');
    await submit();
    expect(changeProcurementQuantity).not.toHaveBeenCalled();
    expect(text(el.querySelector('#proc-qty-err'))).toBe('Bu birim kesirli miktar kabul etmez.');
  });

  it('503 and network keep the typed values with the documented texts', async () => {
    const changeProcurementQuantity = vi.fn().mockRejectedValueOnce(problem(503, 'SERVICE_BUSY')).mockRejectedValueOnce(new NetworkError('x'));
    const { el, type, submit } = await setupDetail(APPROVE, { changeProcurementQuantity });
    await type('#proc-qty', '40');
    await submit();
    expect(text(el.querySelector('.alert-error'))).toBe('Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.');
    await submit();
    expect(text(el.querySelector('.alert-error'))).toContain('Bağlantı koptu.');
    expect(el.querySelector<HTMLInputElement>('#proc-qty')!.value).toBe('40');
  });

  it('403 hides the controls for the session', async () => {
    const changeProcurementQuantity = vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN'));
    const { el, type, submit } = await setupDetail(APPROVE, { changeProcurementQuantity });
    await type('#proc-qty', '40');
    await submit();
    expect(el.querySelector('#proc-qty')).toBeNull();
  });

  it('unsaved guard: dirty only when quantity or supplier differs', async () => {
    const { cmp, type, choose } = await setupDetail(APPROVE);
    const c = cmp as unknown as { hasUnsaved(): boolean };
    expect(c.hasUnsaved()).toBe(false);
    await type('#proc-qty', '40');
    expect(c.hasUnsaved()).toBe(true);
    await type('#proc-qty', '30');
    expect(c.hasUnsaved()).toBe(false);
    await choose('6');
    expect(c.hasUnsaved()).toBe(true);
  });

  it('reject: empty reason blocked, reason trimmed, ETag sent, closed state shown', async () => {
    const rejectProcurementRequest = vi.fn().mockResolvedValue({ value: detail({ status: 'REJECTED', rejectedBy: { userId: 1, displayName: 'Ayşe' }, rejectReason: 'Stok yeterli' }), etag: '"p7"' });
    const { el, type, click, flush } = await setupDetail(APPROVE, { rejectProcurementRequest });
    await click('Reddet');
    const submitBtn = () => Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Talebi reddet')!;
    expect(submitBtn().disabled).toBe(true);
    await type('#proc-reason', '   ');
    expect(submitBtn().disabled).toBe(true);
    await type('#proc-reason', '  Stok yeterli  ');
    submitBtn().click();
    await flush();
    expect(rejectProcurementRequest).toHaveBeenCalledWith(9, 'Stok yeterli', '"p1"');
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(text(el)).toContain('Talep reddedildi.');
    expect(el.querySelector('#proc-qty')).toBeNull();
  });

  it('reject: a preset fills the reason and a 500-char limit is enforced', async () => {
    const rejectProcurementRequest = vi.fn();
    const { el, type, click, flush } = await setupDetail(APPROVE, { rejectProcurementRequest });
    await click('Reddet');
    await click('Stok yeterli');
    expect(el.querySelector<HTMLTextAreaElement>('#proc-reason')!.value).toBe('Stok yeterli');
    await type('#proc-reason', 'x'.repeat(501));
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Talebi reddet')!.click();
    await flush();
    expect(rejectProcurementRequest).not.toHaveBeenCalled();
    expect(text(el.querySelector('#proc-reason-err'))).toBe('En fazla 500 karakter.');
  });

  it('reject 409 STALE_VERSION closes the dialog and shows the conflict alert', async () => {
    const rejectProcurementRequest = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, type, click, flush } = await setupDetail(APPROVE, { rejectProcurementRequest });
    await click('Reddet');
    await type('#proc-reason', 'gerek yok');
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === 'Talebi reddet')!.click();
    await flush();
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(text(el.querySelector('.alert-warn[role=alert]'))).toContain('Talep siz düzenlerken değişti.');
  });

  it('options 403 falls back to read-only supplier with retry', async () => {
    const getVariantSuppliers = vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN'));
    const { el } = await setupDetail(APPROVE, { getVariantSuppliers });
    expect(el.querySelector('#proc-supplier')).toBeNull();
    expect(text(el)).toContain('Tedarikçi listesi yüklenemedi.');
  });

  it('a saved supplier that is no longer mapped is shown with a warning and cannot be re-picked', async () => {
    const { el } = await setupDetail(APPROVE, {}, detail({ supplier: sup(99) }));
    expect(text(el)).toContain('Bu tedarikçi artık seçilemez');
    const gone = Array.from(el.querySelectorAll<HTMLOptionElement>('#proc-supplier option')).find((o) => text(o).includes('seçilemez'))!;
    expect(gone.disabled).toBe(true);
    expect(gone.selected).toBe(true);
  });
});
