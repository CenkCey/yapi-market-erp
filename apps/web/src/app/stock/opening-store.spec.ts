import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ApiClient, ApiError, NetworkError, OpeningBalance, OpeningBalanceLine, ProductVariantDetail, UnitSummary } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { cellKey } from './opening-draft';
import { BUSY_MESSAGE, GENERIC_MESSAGE, OpeningDraftStore, POST_NETWORK_MESSAGE } from './opening-store';

const CUVAL: UnitSummary = { unitId: 1, code: 'CUV', name: 'Çuval', allowsFractionalQuantity: false };
const METRE: UnitSummary = { unitId: 2, code: 'M', name: 'Metre', allowsFractionalQuantity: true };
const MANAGER = ['OpeningBalance.Post', 'Stock.Read', 'Catalog.Read'];

const line = (variantId: number, location: string, quantity: string, unit = CUVAL, isActive = true): OpeningBalanceLine => ({
  lineId: variantId * 10, variantId, sku: 'SKU-' + variantId, productFamilyName: 'Ürün ' + variantId, unit, isActive, location, quantity,
});
const doc = (over: Partial<OpeningBalance> = {}): OpeningBalance => ({
  openingBalanceId: 505,
  status: 'DRAFT',
  lines: [line(10, 'SHELF_AREA', '20.000'), line(10, 'WAREHOUSE', '140.000'), line(11, 'WAREHOUSE', '35.500', METRE)],
  createdAt: '2026-11-07T06:12:00Z',
  createdBy: { userId: '1', displayName: 'Mehmet Demir' },
  postedAt: null,
  postedBy: null,
  cancelledAt: null,
  cancelledBy: null,
  ...over,
});
const versioned = (value: OpeningBalance, etag = '"v1"') => ({ value, etag });
const apiError = (status: number, code: string, extra: Record<string, unknown> = {}, retryAfter?: number) =>
  new ApiError(status, { code, status, title: 't', detail: 'DETAIL TEXT', type: 'x', traceId: 'z', ...extra } as never, retryAfter);
const bal = (onHand: string) => ({ onHand, reserved: '0.000', available: onHand });
const variant = (id: number, unit = CUVAL, isActive = true): ProductVariantDetail => ({
  variantId: id,
  sku: 'SKU-' + id,
  salesPrice: '1.00',
  isActive,
  unit,
  productFamily: { productFamilyId: 1, name: 'Ürün ' + id, brand: null, category: { categoryId: 1, name: 'K' } },
  stock: { shelf: bal('0.000'), warehouse: bal('0.000'), inTransit: bal('0.000'), total: '0.000', committed: '0.000' },
  attributeValues: [],
  shelfAssignment: null,
  stockPolicy: { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null },
});

function setup(permissions: string[] = MANAGER, api: Record<string, unknown> = {}) {
  const fake = {
    getOpeningBalance: vi.fn(),
    createOpeningBalance: vi.fn(),
    replaceOpeningBalanceLines: vi.fn(),
    postOpeningBalance: vi.fn(),
    cancelOpeningBalance: vi.fn(),
    getVariant: vi.fn(),
    ...api,
  };
  TestBed.configureTestingModule({
    providers: [
      OpeningDraftStore,
      { provide: ApiClient, useValue: fake },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
    ],
  });
  const store = TestBed.inject(OpeningDraftStore);
  store.retryDelayMs = 0;
  return { store, api: fake };
}

async function openDraft(permissions = MANAGER, api: Record<string, unknown> = {}, document = doc()) {
  const ctx = setup(permissions, { getOpeningBalance: vi.fn().mockResolvedValue(versioned(document)), ...api });
  await ctx.store.open(String(document.openingBalanceId));
  return ctx;
}

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('OpeningDraftStore: opening', () => {
  it('"yeni" is a ready empty sheet with no request', async () => {
    const { store, api } = setup();
    await store.open('yeni');
    expect(store.state()).toBe('ready');
    expect(store.rows()).toEqual([]);
    expect(store.documentId()).toBeNull();
    expect(api.getOpeningBalance).not.toHaveBeenCalled();
  });

  it.each(['abc', '0', '-1', '1.5', '', '12345678901234567', '9007199254740993'])('%s is an invalid id and never requested', async (param) => {
    const { store, api } = setup();
    await store.open(param);
    expect(store.state()).toBe('invalid');
    expect(api.getOpeningBalance).not.toHaveBeenCalled();
  });

  it('loads a draft: one row per variant, quantities as input text, clean baseline', async () => {
    const { store, api } = await openDraft();
    expect(api.getOpeningBalance).toHaveBeenCalledWith(505);
    expect(store.state()).toBe('ready');
    expect(store.rows().map((r) => [r.variantId, r.shelf, r.warehouse])).toEqual([[10, '20', '140'], [11, '', '35,5']]);
    expect(store.changes()).toBe(0);
    expect(store.dirty()).toBe(false);
    expect(store.editable()).toBe(true);
  });

  it('404 is notfound, other failures are a retryable error', async () => {
    const a = setup(MANAGER, { getOpeningBalance: vi.fn().mockRejectedValue(apiError(404, 'NOT_FOUND')) });
    await a.store.open('9');
    expect(a.store.state()).toBe('notfound');
    TestBed.resetTestingModule();
    const b = setup(MANAGER, { getOpeningBalance: vi.fn().mockRejectedValue(new NetworkError()) });
    await b.store.open('9');
    expect(b.store.state()).toBe('error');
    expect(b.store.failure()?.kind).toBe('network');
  });
});

describe('OpeningDraftStore: role gating', () => {
  it('without OpeningBalance.Post a draft is read-only and no write is ever sent', async () => {
    const { store, api } = await openDraft(['Stock.Read']);
    expect(store.canPost()).toBe(false);
    expect(store.editable()).toBe(false);
    store.setCellText(10, 'SHELF_AREA', '99');
    expect(store.dirty()).toBe(false);
    expect(await store.save()).toBe(false);
    expect(await store.requestPost()).toBe(false);
    store.requestCancel();
    expect(store.cancelOpen()).toBe(false);
    expect(api.replaceOpeningBalanceLines).not.toHaveBeenCalled();
    expect(api.createOpeningBalance).not.toHaveBeenCalled();
  });

  it('POSTED and CANCELLED documents are read-only even for a Manager', async () => {
    for (const status of ['POSTED', 'CANCELLED']) {
      TestBed.resetTestingModule();
      const { store } = await openDraft(MANAGER, {}, doc({ status }));
      expect(store.editable()).toBe(false);
      expect(await store.save()).toBe(false);
    }
  });

  it('a 403 on a write switches the sheet to read-only', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    api.replaceOpeningBalanceLines.mockRejectedValue(apiError(403, 'FORBIDDEN'));
    expect(await store.save()).toBe(false);
    expect(store.notice()).toEqual({ kind: 'forbidden' });
    expect(store.editable()).toBe(false);
  });
});

describe('OpeningDraftStore: entry bar', () => {
  it('looks a Varyant No up with parseVariantId and shows 404 / invalid / transport states', async () => {
    const { store, api } = setup(MANAGER, { getVariant: vi.fn() });
    await store.open('yeni');
    store.setEntryVid('abc');
    expect(await store.resolveEntry()).toBeNull();
    expect(store.lookup().state).toBe('invalid');
    store.setEntryVid('0');
    await store.resolveEntry();
    expect(store.lookup().state).toBe('invalid');
    expect(api.getVariant).not.toHaveBeenCalled();
    api.getVariant.mockRejectedValueOnce(apiError(404, 'VARIANT_NOT_FOUND'));
    store.setEntryVid('777');
    await store.resolveEntry();
    expect(api.getVariant).toHaveBeenCalledWith(777);
    expect(store.lookup().state).toBe('notfound');
    api.getVariant.mockRejectedValueOnce(new NetworkError());
    store.setEntryVid('778');
    await store.resolveEntry();
    expect(store.lookup().state).toBe('error');
  });

  it('Enter and blur share one request', async () => {
    const { store, api } = setup(MANAGER, { getVariant: vi.fn().mockResolvedValue(variant(5)) });
    await store.open('yeni');
    store.setEntryVid('5');
    const [a, b] = await Promise.all([store.resolveEntry(), store.resolveEntry()]);
    expect(a?.variantId).toBe(5);
    expect(b?.variantId).toBe(5);
    expect(api.getVariant).toHaveBeenCalledTimes(1);
  });

  it('adds a row with unit-aware validation, trims, and resets the entry bar', async () => {
    const { store } = setup(MANAGER, { getVariant: vi.fn().mockResolvedValue(variant(5, CUVAL)) });
    await store.open('yeni');
    store.setEntryVid(' 5 ');
    store.setEntryQuantity('SHELF_AREA', '12,5');
    store.setEntryQuantity('WAREHOUSE', '');
    expect(await store.addEntry()).toBe(false);
    expect(store.entryErrors().shelf).toBe('Çuval kesirli olamaz. Tam sayı girin.');
    store.setEntryQuantity('SHELF_AREA', '12'); // an error already shown is re-checked live and clears
    expect(store.entryErrors().shelf).toBeUndefined();
    expect(await store.addEntry()).toBe(true);
    expect(store.rows().map((r) => [r.variantId, r.shelf, r.warehouse, r.unit.name])).toEqual([[5, '12', '', 'Çuval']]);
    expect(store.entryVid()).toBe('');
    expect(store.lookup().state).toBe('idle');
  });

  it('refuses an empty row and a duplicate variant', async () => {
    const { store } = setup(MANAGER, { getVariant: vi.fn().mockResolvedValue(variant(10)) });
    await store.open('yeni');
    store.setEntryVid('10');
    expect(await store.addEntry()).toBe(false);
    expect(store.entryErrors().general).toContain('En az bir konum');
    store.setEntryQuantity('WAREHOUSE', '4');
    expect(await store.addEntry()).toBe(true);
    store.setEntryVid('10');
    store.setEntryQuantity('SHELF_AREA', '1');
    expect(await store.addEntry()).toBe(false);
    const lookup = store.lookup();
    expect(lookup.state === 'found' && lookup.duplicate).toBe(true);
    expect(store.rows()).toHaveLength(1);
  });

  it('keeps an inactive variant (marked) and enforces the 1000-line limit', async () => {
    const { store } = setup(MANAGER, { getVariant: vi.fn().mockResolvedValue(variant(9000, METRE, false)) });
    await store.open('yeni');
    store.rows.set(Array.from({ length: 500 }, (_, i) => ({ variantId: i + 1, sku: 's', name: 'n', unit: CUVAL, isActive: true, shelf: '1', warehouse: '1' })));
    expect(store.summary().lines).toBe(1000);
    expect(store.lineLimitReached()).toBe(true);
    store.setEntryVid('9000');
    store.setEntryQuantity('SHELF_AREA', '1');
    expect(await store.addEntry()).toBe(false);
    expect(store.entryErrors().general).toBe('Bir belgede en fazla 1000 satır olabilir.');
    store.removeRow(1);
    expect(await store.addEntry()).toBe(true);
    expect(store.rows().at(-1)).toMatchObject({ variantId: 9000, isActive: false });
  });
});

describe('OpeningDraftStore: save', () => {
  it('first save creates (POST), keeps the ETag, then edits PUT with If-Match', async () => {
    const created = doc({ openingBalanceId: 600 });
    const { store, api } = setup(MANAGER, {
      getVariant: vi.fn().mockResolvedValue(variant(10)),
      createOpeningBalance: vi.fn().mockResolvedValue({ ...versioned(created, '"e1"'), location: '/api/v1/opening-balances/600' }),
      replaceOpeningBalanceLines: vi.fn().mockResolvedValue(versioned(created, '"e2"')),
    });
    await store.open('yeni');
    store.setEntryVid('10');
    store.setEntryQuantity('SHELF_AREA', '20');
    await store.addEntry();
    expect(store.dirty()).toBe(true);
    expect(await store.save()).toBe(true);
    expect(api.createOpeningBalance).toHaveBeenCalledWith([{ variantId: 10, location: 'SHELF_AREA', quantity: '20.000' }]);
    expect(store.documentId()).toBe(600);
    expect(store.changes()).toBe(0);
    expect(store.savedAt()).not.toBeNull();
    store.setCellText(10, 'WAREHOUSE', '3,5');
    expect(store.errorEntries()[0].message).toContain('kesirli olamaz');
    store.setCellText(10, 'WAREHOUSE', '3');
    expect(await store.save()).toBe(true);
    expect(api.replaceOpeningBalanceLines).toHaveBeenCalledWith(
      600,
      [{ variantId: 10, location: 'SHELF_AREA', quantity: '20.000' }, { variantId: 10, location: 'WAREHOUSE', quantity: '3.000' }],
      '"e1"',
    );
    store.setCellText(10, 'WAREHOUSE', '4');
    await store.save();
    expect(api.replaceOpeningBalanceLines).toHaveBeenLastCalledWith(600, expect.anything(), '"e2"');
  });

  it('local validation failures never reach the API and surface in the summary', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '12,5'); // Çuval: no fractions
    expect(store.visibleErrors()).toHaveLength(0); // not touched, not submitted yet
    expect(await store.save()).toBe(false);
    expect(api.replaceOpeningBalanceLines).not.toHaveBeenCalled();
    expect(store.visibleErrors().map((e) => [e.inputId, e.label])).toEqual([['q-10-s', 'Ürün 10 · Raf alanı']]);
    expect(store.blockReason()).toBe('Önce 1 hatayı düzeltin.');
    store.setCellText(10, 'SHELF_AREA', '12');
    expect(store.visibleErrors()).toHaveLength(0); // re-validated on input
  });

  it('shows an error on blur before any save attempt', async () => {
    const { store } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '0');
    expect(store.cellError(10, 'SHELF_AREA')).toBeNull();
    store.touch(10, 'SHELF_AREA');
    expect(store.cellError(10, 'SHELF_AREA')).toContain('boş bırakın');
  });

  it('refuses to save a sheet with no quantity', async () => {
    const { store, api } = await openDraft();
    store.removeRow(10);
    store.removeRow(11);
    expect(await store.save()).toBe(false);
    expect(store.generalErrors()[0]).toContain('En az bir');
    expect(api.replaceOpeningBalanceLines).not.toHaveBeenCalled();
  });

  it('maps 400 lines[i].* back to row/cell by index and never shows the server text', async () => {
    const { store, api } = await openDraft();
    store.setCellText(11, 'SHELF_AREA', '2'); // lines: 10 S, 10 W, 11 S, 11 W
    api.replaceOpeningBalanceLines.mockRejectedValue(
      apiError(400, 'VALIDATION_FAILED', { errors: { 'lines[1].quantity': ['SERVER TEXT'], 'lines[2].variantId': ['SERVER TEXT'] } }),
    );
    expect(await store.save()).toBe(false);
    expect(store.cellError(10, 'WAREHOUSE')).toBe('Sunucu bu miktarı kabul etmedi (pozitif, birime uygun, en çok 3 ondalık).');
    expect(store.rowError(11)).toBe('Varyant bulunamadı.');
    expect(store.notice()).toBeNull();
    expect(store.visibleErrors().map((e) => e.message).join()).not.toContain('SERVER TEXT');
    store.setCellText(10, 'WAREHOUSE', '141'); // editing a cell clears its server error
    expect(store.cellError(10, 'WAREHOUSE')).toBeNull();
  });

  it('a 400 that cannot be placed is the generic message', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    api.replaceOpeningBalanceLines.mockRejectedValue(apiError(400, 'VALIDATION_FAILED', { errors: { 'If-Match': ['x'] } }));
    await store.save();
    expect(store.notice()).toEqual({ kind: 'generic', message: GENERIC_MESSAGE });
  });

  it('409 STALE_VERSION: banner with the unsaved count; reload replaces local rows', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '99');
    store.removeRow(11);
    api.replaceOpeningBalanceLines.mockRejectedValue(apiError(409, 'STALE_VERSION'));
    expect(await store.save()).toBe(false);
    expect(store.notice()).toEqual({ kind: 'stale', changes: 2 });
    expect(store.rows()).toHaveLength(1); // local edits are kept until the user decides
    api.getOpeningBalance.mockResolvedValue(versioned(doc({ lines: [line(10, 'SHELF_AREA', '25.000')] }), '"v2"'));
    await store.reloadLatest();
    expect(store.notice()).toBeNull();
    expect(store.rows().map((r) => r.shelf)).toEqual(['25']);
    expect(store.dirty()).toBe(false);
    store.setCellText(10, 'SHELF_AREA', '26');
    api.replaceOpeningBalanceLines.mockResolvedValue(versioned(doc(), '"v3"'));
    await store.save();
    expect(api.replaceOpeningBalanceLines).toHaveBeenLastCalledWith(505, expect.anything(), '"v2"');
  });

  it('copies the sheet as tab-separated text', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal('navigator', { clipboard: { writeText } });
    try {
      const { store } = await openDraft();
      expect(await store.copyRows()).toBe(true);
      expect(writeText).toHaveBeenCalledWith('10\t20\t140\n11\t\t35,5');
      writeText.mockRejectedValue(new Error('denied'));
      expect(await store.copyRows()).toBe(false);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('503 SERVICE_BUSY: one silent retry, then a banner whose Tekrar dene runs the save again', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    api.replaceOpeningBalanceLines.mockRejectedValueOnce(apiError(503, 'SERVICE_BUSY', {}, 1)).mockResolvedValueOnce(versioned(doc(), '"v2"'));
    expect(await store.save()).toBe(true);
    expect(api.replaceOpeningBalanceLines).toHaveBeenCalledTimes(2);
    expect(store.notice()).toBeNull();

    store.setCellText(10, 'SHELF_AREA', '22');
    api.replaceOpeningBalanceLines.mockReset();
    api.replaceOpeningBalanceLines.mockRejectedValue(apiError(503, 'SERVICE_BUSY'));
    expect(await store.save()).toBe(false);
    expect(api.replaceOpeningBalanceLines).toHaveBeenCalledTimes(2);
    expect(store.notice()).toEqual({ kind: 'busy', retry: 'save' });
    api.replaceOpeningBalanceLines.mockResolvedValue(versioned(doc(), '"v3"'));
    await store.retryNotice();
    expect(store.notice()).toBeNull();
    expect(store.dirty()).toBe(false);
  });

  it('a network loss on save is a retryable banner', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    api.replaceOpeningBalanceLines.mockRejectedValue(new NetworkError());
    await store.save();
    expect(store.notice()).toMatchObject({ kind: 'network', retry: 'save' });
    expect(store.dirty()).toBe(true);
  });

  it('428, 400 outside lines and IDEMPOTENCY_KEY_REUSED show the generic text, never the code', async () => {
    for (const error of [apiError(428, 'PRECONDITION_REQUIRED'), apiError(400, 'VALIDATION_FAILED'), apiError(409, 'IDEMPOTENCY_KEY_REUSED'), new Error('boom')]) {
      TestBed.resetTestingModule();
      const { store, api } = await openDraft();
      store.setCellText(10, 'SHELF_AREA', '21');
      api.replaceOpeningBalanceLines.mockRejectedValue(error);
      await store.save();
      const notice = store.notice();
      expect(notice).toEqual({ kind: 'generic', message: GENERIC_MESSAGE });
      expect(JSON.stringify(notice)).not.toMatch(/428|PRECONDITION|IDEMPOTENCY|DETAIL TEXT/);
    }
  });

  it('a 404 on save turns the page into not found', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    api.replaceOpeningBalanceLines.mockRejectedValue(apiError(404, 'NOT_FOUND'));
    await store.save();
    expect(store.state()).toBe('notfound');
  });

  it('ignores a second save while one is in flight', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    let release!: (v: unknown) => void;
    api.replaceOpeningBalanceLines.mockReturnValue(new Promise((resolve) => (release = resolve)));
    const first = store.save();
    expect(await store.save()).toBe(false);
    release(versioned(doc(), '"v2"'));
    expect(await first).toBe(true);
    expect(api.replaceOpeningBalanceLines).toHaveBeenCalledTimes(1);
  });
});

describe('OpeningDraftStore: post', () => {
  it('opens the confirmation for a clean draft without saving, with a key per dialog', async () => {
    const { store, api } = await openDraft();
    expect(await store.requestPost()).toBe(true);
    expect(api.replaceOpeningBalanceLines).not.toHaveBeenCalled();
    const first = store.postDialog()!;
    expect(first).toMatchObject({ phase: 'idle', error: null });
    expect(first.key.length).toBeGreaterThan(8);
    store.closePostDialog();
    expect(store.postDialog()).toBeNull();
    await store.requestPost();
    expect(store.postDialog()!.key).not.toBe(first.key);
  });

  it('"Kesinleştir" saves a dirty draft first; a failed save never opens the dialog', async () => {
    const { store, api } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    api.replaceOpeningBalanceLines.mockRejectedValueOnce(apiError(409, 'STALE_VERSION'));
    expect(await store.requestPost()).toBe(false);
    expect(store.postDialog()).toBeNull();
    expect(store.notice()?.kind).toBe('stale');
    api.replaceOpeningBalanceLines.mockResolvedValue(versioned(doc(), '"v2"'));
    expect(await store.requestPost()).toBe(true);
    expect(api.replaceOpeningBalanceLines).toHaveBeenCalledTimes(2);
    expect(store.postDialog()).not.toBeNull();
  });

  it('is blocked while there are errors or no quantity, with the reason', async () => {
    const { store } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', 'x');
    expect(store.blockReason()).toBe('Önce 1 hatayı düzeltin.');
    expect(await store.requestPost()).toBe(false);
    expect(store.postDialog()).toBeNull();
    expect(store.visibleErrorCount()).toBe(1);
  });

  it('posts with If-Match and the dialog key; success makes the page read-only POSTED with the line count', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockResolvedValue(versioned(doc({ status: 'POSTED', postedAt: '2026-11-07T11:32:00Z', postedBy: { userId: '1', displayName: 'Mehmet Demir' } }), '"v9"'));
    await store.requestPost();
    const key = store.postDialog()!.key;
    await store.confirmPost();
    expect(api.postOpeningBalance).toHaveBeenCalledWith(505, '"v1"', key);
    expect(store.postDialog()).toBeNull();
    expect(store.status()).toBe('POSTED');
    expect(store.editable()).toBe(false);
    expect(store.notice()).toMatchObject({ kind: 'posted', id: 505, count: 3 });
  });

  it('SERVICE_BUSY: one silent retry, then Tekrar dene, always with the SAME key', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(503, 'SERVICE_BUSY', {}, 1));
    await store.requestPost();
    const key = store.postDialog()!.key;
    await store.confirmPost();
    expect(api.postOpeningBalance).toHaveBeenCalledTimes(2);
    expect(store.postDialog()).toMatchObject({ phase: 'error', error: BUSY_MESSAGE, key });
    expect(store.postDialog()!.retryReady).toBe(false);
    await tick();
    expect(store.postDialog()!.retryReady).toBe(true);

    api.postOpeningBalance.mockResolvedValue(versioned(doc({ status: 'POSTED' }), '"v9"'));
    await store.confirmPost();
    expect(api.postOpeningBalance).toHaveBeenCalledTimes(3);
    const keys = api.postOpeningBalance.mock.calls.map((c: unknown[]) => c[2]);
    expect(new Set(keys)).toEqual(new Set([key]));
    expect(store.status()).toBe('POSTED');
  });

  it('a silent retry that succeeds posts once with the same key', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance
      .mockRejectedValueOnce(apiError(503, 'SERVICE_BUSY'))
      .mockResolvedValueOnce(versioned(doc({ status: 'POSTED' }), '"v9"'));
    await store.requestPost();
    await store.confirmPost();
    expect(api.postOpeningBalance).toHaveBeenCalledTimes(2);
    expect(api.postOpeningBalance.mock.calls[0][2]).toBe(api.postOpeningBalance.mock.calls[1][2]);
    expect(store.postDialog()).toBeNull();
  });

  it('a network loss keeps the dialog open and retries with the same key', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValueOnce(new NetworkError()).mockResolvedValueOnce(versioned(doc({ status: 'POSTED' }), '"v9"'));
    await store.requestPost();
    const key = store.postDialog()!.key;
    await store.confirmPost();
    expect(store.postDialog()).toMatchObject({ phase: 'error', error: POST_NETWORK_MESSAGE, retryReady: true, key });
    await store.confirmPost();
    expect(api.postOpeningBalance.mock.calls.map((c: unknown[]) => c[2])).toEqual([key, key]);
    expect(store.status()).toBe('POSTED');
  });

  it('ignores a second confirm while posting', async () => {
    const { store, api } = await openDraft();
    let release!: (v: unknown) => void;
    api.postOpeningBalance.mockReturnValue(new Promise((resolve) => (release = resolve)));
    await store.requestPost();
    const first = store.confirmPost();
    expect(store.postDialog()!.phase).toBe('busy');
    await store.confirmPost();
    store.closePostDialog(); // Esc and scrim are inert while busy
    expect(store.postDialog()).not.toBeNull();
    release(versioned(doc({ status: 'POSTED' }), '"v9"'));
    await first;
    expect(api.postOpeningBalance).toHaveBeenCalledTimes(1);
  });

  it('409 STALE_VERSION closes the dialog and shows the banner', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(409, 'STALE_VERSION'));
    await store.requestPost();
    await store.confirmPost();
    expect(store.postDialog()).toBeNull();
    expect(store.notice()).toEqual({ kind: 'stale', changes: 0 });
  });

  it('409 INVALID_STATE_TRANSITION reloads the document and says who posted it', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(409, 'INVALID_STATE_TRANSITION'));
    api.getOpeningBalance.mockResolvedValue(
      versioned(doc({ status: 'POSTED', postedAt: '2026-11-07T11:05:00Z', postedBy: { userId: '2', displayName: 'Ayşe Kaya' } }), '"v5"'),
    );
    await store.requestPost();
    await store.confirmPost();
    expect(store.postDialog()).toBeNull();
    const notice = store.notice();
    expect(notice?.kind).toBe('invalid-state');
    expect(notice && 'message' in notice ? notice.message : '').toMatch(/Bu belge artık taslak değil\. .*Ayşe Kaya kesinleştirdi\./);
    expect(store.status()).toBe('POSTED');
    expect(store.editable()).toBe(false);
  });

  it('INVALID_STATE_TRANSITION for a cancelled document says it was cancelled', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(409, 'INVALID_STATE_TRANSITION'));
    api.getOpeningBalance.mockResolvedValue(
      versioned(doc({ status: 'CANCELLED', cancelledAt: '2026-11-07T11:05:00Z', cancelledBy: { userId: '2', displayName: 'Ayşe Kaya' } }), '"v5"'),
    );
    await store.requestPost();
    await store.confirmPost();
    const notice = store.notice();
    expect(notice && 'message' in notice ? notice.message : '').toContain('Ayşe Kaya iptal etti.');
  });

  it('409 OPENING_BALANCE_EXISTS marks the structured conflicts (never parses detail) and blocks posting', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(
      apiError(409, 'OPENING_BALANCE_EXISTS', {
        detail: 'variant 99 location SHELF_AREA already opened', // free text: must be ignored
        conflicts: [{ variantId: 10, location: 'SHELF_AREA' }, { variantId: 11, location: 'WAREHOUSE' }, { variantId: 99, location: 'WAREHOUSE' }],
      }),
    );
    await store.requestPost();
    await store.confirmPost();
    expect(store.postDialog()).toBeNull();
    expect(store.notice()).toEqual({ kind: 'exists', count: 2 }); // 99 is not in the sheet
    expect(store.isBlocked(10, 'SHELF_AREA')).toBe(true);
    expect(store.isBlocked(11, 'WAREHOUSE')).toBe(true);
    expect(store.isBlocked(10, 'WAREHOUSE')).toBe(false);
    expect(store.blockReason()).toBe('Önce daha önce açılmış 2 konumu temizleyin.');
    expect(await store.requestPost()).toBe(false);
    store.clearCell(10, 'SHELF_AREA');
    store.removeRow(11);
    expect(store.blockedCount()).toBe(0);
    expect(store.blockReason()).toBeNull();
    expect(store.rows().find((r) => r.variantId === 10)?.shelf).toBe('');
  });

  it('OPENING_BALANCE_EXISTS without structured conflicts still closes the dialog with an honest banner', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(409, 'OPENING_BALANCE_EXISTS', { detail: 'free text' }));
    await store.requestPost();
    await store.confirmPost();
    expect(store.notice()).toEqual({ kind: 'exists', count: 0 });
    expect(store.blockedCount()).toBe(0);
  });

  it('malformed conflict elements are dropped, valid ones still mark', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(
      apiError(409, 'OPENING_BALANCE_EXISTS', {
        conflicts: [null, 7, 'x', {}, { variantId: '10', location: 'SHELF_AREA' }, { variantId: 10.5, location: 'SHELF_AREA' }, { variantId: 0, location: 'SHELF_AREA' }, { variantId: 10, location: 5 }, { variantId: 10, location: 'SHELF_AREA' }],
      }),
    );
    await store.requestPost();
    await store.confirmPost();
    expect(store.notice()).toEqual({ kind: 'exists', count: 1 });
    expect(store.isBlocked(10, 'SHELF_AREA')).toBe(true);
  });

  it('combined reason names both errors and blocked cells', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(409, 'OPENING_BALANCE_EXISTS', { conflicts: [{ variantId: 10, location: 'SHELF_AREA' }] }));
    await store.requestPost();
    await store.confirmPost();
    store.setCellText(10, 'WAREHOUSE', 'abc');
    expect(store.blockReason()).toBe('Önce 1 hatayı düzeltin ve daha önce açılmış 1 konumu temizleyin.');
  });

  it('403 on post makes the sheet read-only', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(403, 'FORBIDDEN'));
    await store.requestPost();
    await store.confirmPost();
    expect(store.notice()).toEqual({ kind: 'forbidden' });
    expect(store.editable()).toBe(false);
  });

  it('a post replay error (IDEMPOTENCY_KEY_REUSED) closes the dialog with the generic text', async () => {
    const { store, api } = await openDraft();
    api.postOpeningBalance.mockRejectedValue(apiError(409, 'IDEMPOTENCY_KEY_REUSED'));
    await store.requestPost();
    await store.confirmPost();
    expect(store.postDialog()).toBeNull();
    expect(store.notice()).toEqual({ kind: 'generic', message: GENERIC_MESSAGE });
  });
});

describe('OpeningDraftStore: cancel', () => {
  it('discarding a draft sends If-Match and shows the read-only CANCELLED document', async () => {
    const { store, api } = await openDraft();
    api.cancelOpeningBalance.mockResolvedValue(versioned(doc({ status: 'CANCELLED', cancelledAt: '2026-11-07T12:00:00Z', cancelledBy: { userId: '1', displayName: 'Mehmet Demir' } }), '"v7"'));
    store.requestCancel();
    expect(store.cancelOpen()).toBe(true);
    await store.confirmCancel();
    expect(api.cancelOpeningBalance).toHaveBeenCalledWith(505, '"v1"');
    expect(store.cancelOpen()).toBe(false);
    expect(store.status()).toBe('CANCELLED');
    expect(store.editable()).toBe(false);
    expect(store.notice()).toEqual({ kind: 'cancelled', id: 505 });
  });

  it('a new draft has nothing to cancel on the server', async () => {
    const { store } = setup();
    await store.open('yeni');
    store.requestCancel();
    expect(store.cancelOpen()).toBe(false);
  });

  it('STALE_VERSION and busy are handled like a save', async () => {
    const { store, api } = await openDraft();
    api.cancelOpeningBalance.mockRejectedValue(apiError(409, 'STALE_VERSION'));
    store.requestCancel();
    await store.confirmCancel();
    expect(store.cancelOpen()).toBe(false);
    expect(store.notice()?.kind).toBe('stale');
    api.cancelOpeningBalance.mockRejectedValue(apiError(503, 'SERVICE_BUSY'));
    store.requestCancel();
    await store.confirmCancel();
    expect(api.cancelOpeningBalance).toHaveBeenCalledTimes(3); // 1 + (1 + 1 silent retry)
    expect(store.notice()).toEqual({ kind: 'busy', retry: 'cancel' });
    api.cancelOpeningBalance.mockResolvedValue(versioned(doc({ status: 'CANCELLED' }), '"v8"'));
    await store.retryNotice();
    expect(store.status()).toBe('CANCELLED');
  });

  it('dirty state is reported for the leave guard only while editable', async () => {
    const { store } = await openDraft();
    store.setCellText(10, 'SHELF_AREA', '21');
    expect(store.dirty()).toBe(true);
    expect(store.errorEntries()).toHaveLength(0);
    expect(cellKey(10, 'SHELF_AREA')).toBe('10:SHELF_AREA');
  });
});
