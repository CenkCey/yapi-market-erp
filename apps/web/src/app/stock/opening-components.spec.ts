import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, ApiError, NetworkError, OpeningBalance, OpeningBalanceLine, UnitSummary } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { OpeningDocumentComponent } from './opening-document';
import { UNSAVED_MESSAGE, unsavedGuard } from '../core/unsaved-guard';
import { OpeningListComponent } from './opening-list';

const CUVAL: UnitSummary = { unitId: 1, code: 'CUV', name: 'Çuval', allowsFractionalQuantity: false };
const METRE: UnitSummary = { unitId: 2, code: 'M', name: 'Metre', allowsFractionalQuantity: true };
const MANAGER = ['OpeningBalance.Post', 'Stock.Read'];
const READER = ['Stock.Read'];

const line = (variantId: number, location: string, quantity: string, unit = CUVAL, isActive = true): OpeningBalanceLine => ({
  lineId: variantId * 10, variantId, sku: 'SKU-' + variantId, productFamilyName: 'Ürün ' + variantId, unit, isActive, location, quantity,
});
const doc = (over: Partial<OpeningBalance> = {}): OpeningBalance => ({
  openingBalanceId: 505,
  status: 'DRAFT',
  lines: [line(10, 'SHELF_AREA', '20.000'), line(10, 'WAREHOUSE', '1200.000'), line(11, 'WAREHOUSE', '35.500', METRE, false)],
  createdAt: '2026-11-07T06:12:00Z',
  createdBy: { userId: '1', displayName: 'Mehmet Demir' },
  postedAt: null, postedBy: null, cancelledAt: null, cancelledBy: null,
  ...over,
});
const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

function configure(permissions: string[], api: Record<string, unknown>, route: Record<string, unknown>) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({ varyant: '1234' }) }, ...route } },
    ],
  });
}

describe('OpeningListComponent', () => {
  const item = (id: number, status: string, postedAt: string | null = null) => ({
    openingBalanceId: id, status, lineCount: 6, createdAt: '2026-11-06T13:21:00Z', createdBy: { userId: '1', displayName: 'Ayşe Kaya' }, postedAt,
  });

  async function setup(permissions: string[], list: unknown, query: Record<string, string> = {}) {
    const api = { listOpeningBalances: list };
    configure(permissions, api, { queryParamMap: of(convertToParamMap(query)) });
    const fixture = TestBed.createComponent(OpeningListComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    return { fixture, el: fixture.nativeElement as HTMLElement, api };
  }

  it('requests newest first, 25 per page, no status filter by default', async () => {
    const { api } = await setup(MANAGER, vi.fn().mockResolvedValue({ items: [item(505, 'DRAFT')], totalCount: 1, page: 1, pageSize: 25 }));
    expect(api.listOpeningBalances).toHaveBeenCalledWith({ page: 1, pageSize: 25, sort: '-createdAt', status: undefined });
  });

  it('renders documents with text status badges and a dash for an unposted document', async () => {
    const rows = [item(505, 'DRAFT'), item(504, 'POSTED', '2026-11-06T13:40:00Z'), item(503, 'CANCELLED'), item(502, 'SOMETHING_NEW')];
    const { el } = await setup(MANAGER, vi.fn().mockResolvedValue({ items: rows, totalCount: 4, page: 1, pageSize: 25 }));
    expect(text(el.querySelector('.page-sub'))).toBe('4 belge · yalnızca Yönetici oluşturur ve kesinleştirir');
    const trs = Array.from(el.querySelectorAll('tbody tr'));
    expect(trs.map((tr) => text(tr.querySelector('.badge')))).toEqual(['Taslak', 'Kesinleşti', 'İptal edildi', 'SOMETHING_NEW']);
    expect(trs[0].querySelector('a')?.getAttribute('href')).toBe('/stok/acilis/505');
    expect(text(trs[0].querySelector('a'))).toBe('Açılış #505');
    expect(text(trs[0].querySelectorAll('td')[5])).toContain('Kesinleşmedi');
    expect(text(trs[1].querySelectorAll('td')[5])).not.toContain('Kesinleşmedi');
  });

  it('shows "Yeni açılış belgesi" only to users holding OpeningBalance.Post', async () => {
    const page = { items: [item(1, 'POSTED', '2026-11-06T13:40:00Z')], totalCount: 1, page: 1, pageSize: 25 };
    const manager = await setup(MANAGER, vi.fn().mockResolvedValue(page));
    expect(manager.el.querySelector('a[href="/stok/acilis/yeni"]')).not.toBeNull();
    TestBed.resetTestingModule();
    const reader = await setup(READER, vi.fn().mockResolvedValue(page));
    expect(reader.el.querySelector('a[href="/stok/acilis/yeni"]')).toBeNull();
    expect(reader.el.querySelectorAll('tbody tr')).toHaveLength(1);
  });

  it('empty state: text for everyone, the call to action only for the Manager', async () => {
    const empty = { items: [], totalCount: 0, page: 1, pageSize: 25 };
    const manager = await setup(MANAGER, vi.fn().mockResolvedValue(empty));
    expect(text(manager.el.querySelector('.state-title'))).toBe('Henüz açılış belgesi yok.');
    expect(manager.el.querySelector('.state-card a[href="/stok/acilis/yeni"]')).not.toBeNull();
    TestBed.resetTestingModule();
    const reader = await setup(READER, vi.fn().mockResolvedValue(empty));
    expect(text(reader.el.querySelector('.state-title'))).toBe('Henüz açılış belgesi yok.');
    expect(reader.el.querySelector('.state-card a')).toBeNull();
  });

  it('maps the Turkish status parameter to the API filter and offers to clear it', async () => {
    const { api, el } = await setup(MANAGER, vi.fn().mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 25 }), { durum: 'kesinlesti' });
    expect(api.listOpeningBalances).toHaveBeenCalledWith(expect.objectContaining({ status: 'POSTED' }));
    expect(text(el.querySelector('.state-title'))).toBe('Bu filtreyle eşleşen belge yok');
    expect(el.querySelector('.filter-reset')).not.toBeNull();
  });

  it('error state with retry, and forbidden without retry', async () => {
    const failing = await setup(MANAGER, vi.fn().mockRejectedValue(new NetworkError()));
    expect(failing.el.querySelector('[role=alert]')?.textContent).toContain('Açılış belgeleri yüklenemedi');
    expect(failing.el.querySelector('[role=alert] button')?.textContent).toContain('Tekrar dene');
    TestBed.resetTestingModule();
    const forbidden = await setup(READER, vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')));
    expect(forbidden.el.querySelector('[role=alert] button')).toBeNull();
  });
});

describe('OpeningDocumentComponent', () => {
  async function setup(permissions: string[], document: OpeningBalance | Error, param = '505', extra: Record<string, unknown> = {}) {
    const api = {
      getOpeningBalance: document instanceof Error ? vi.fn().mockRejectedValue(document) : vi.fn().mockResolvedValue({ value: document, etag: '"v1"' }),
      replaceOpeningBalanceLines: vi.fn(),
      createOpeningBalance: vi.fn(),
      postOpeningBalance: vi.fn(),
      cancelOpeningBalance: vi.fn(),
      getVariant: vi.fn(),
      ...extra,
    };
    configure(permissions, api, { paramMap: of(convertToParamMap({ openingBalanceId: param })) });
    const fixture = TestBed.createComponent(OpeningDocumentComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    const settle = async () => {
      await fixture.whenStable();
      fixture.detectChanges();
    };
    const click = async (el: Element | null | undefined) => {
      (el as HTMLElement).click();
      await settle();
    };
    const byText = (selector: string, label: string) =>
      Array.from((fixture.nativeElement as HTMLElement).querySelectorAll(selector)).find((e) => text(e).includes(label)) ?? null;
    return { fixture, el: fixture.nativeElement as HTMLElement, api, settle, click, byText };
  }

  it('renders the editable count sheet: named inputs with unit suffix, inactive mark, summary with per-unit totals', async () => {
    const { el } = await setup(MANAGER, doc());
    expect(text(el.querySelector('h1'))).toBe('Açılış #505 Taslak');
    expect(text(el.querySelector('.page-sub'))).toContain('Mehmet Demir');
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    expect(input.getAttribute('aria-label')).toBe('Ürün 10 raf alanı miktarı');
    expect(input.value).toBe('20');
    expect(input.getAttribute('inputmode')).toBe('numeric');
    expect(el.querySelector<HTMLInputElement>('#q-11-w')!.getAttribute('inputmode')).toBe('decimal');
    expect(el.querySelector<HTMLInputElement>('#q-11-w')!.value).toBe('35,5');
    const rows = el.querySelectorAll('.lines tbody tr');
    expect(rows).toHaveLength(2);
    expect(text(rows[1])).toContain('Pasif');
    expect(text(rows[1])).toContain('Pasif varyant. Açılabilir; satışta görünmez.');
    const facts = Array.from(el.querySelectorAll('.aside dt')).map((dt) => text(dt) + ' ' + text(dt.nextElementSibling));
    expect(facts).toEqual(['Varyant 2', 'Satır 3 / 1000', 'Raf alanı 1 satır', 'Depo 2 satır', 'Çuval 1.220', 'Metre 35,5', 'Hata 0', 'Uyarı 1']);
    expect(el.querySelector('.save-state')).toBeNull();
  });

  it('typing marks the sheet unsaved and a bad value shows an accessible error after blur', async () => {
    const { el, settle } = await setup(MANAGER, doc());
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    input.value = '1.200';
    input.dispatchEvent(new Event('input'));
    await settle();
    expect(text(el.querySelector('.save-state'))).toBe('1 kaydedilmemiş değişiklik');
    expect(input.getAttribute('aria-invalid')).toBeNull(); // not touched yet
    input.dispatchEvent(new Event('blur'));
    await settle();
    expect(input.getAttribute('aria-invalid')).toBe('true');
    const errorId = input.getAttribute('aria-describedby')!;
    expect(text(el.querySelector('#' + errorId))).toContain('Tam sayı girin, nokta kullanmayın');
    input.value = '1200';
    input.dispatchEvent(new Event('input'));
    await settle();
    expect(input.getAttribute('aria-invalid')).toBeNull();
  });

  it('a failed save focuses the error summary, whose links jump to the input', async () => {
    const { el, settle, click, byText, api } = await setup(MANAGER, doc());
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    input.value = '0';
    input.dispatchEvent(new Event('input'));
    await click(byText('button', 'Taslağı kaydet'));
    expect(api.replaceOpeningBalanceLines).not.toHaveBeenCalled();
    const summary = el.querySelector<HTMLElement>('#err-summary')!;
    expect(summary.getAttribute('role')).toBe('alert');
    expect(summary.getAttribute('tabindex')).toBe('-1');
    expect(text(summary)).toContain('1 satırda düzeltilmesi gereken hata var');
    await settle();
    expect(document.activeElement).toBe(summary);
    (summary.querySelector('a') as HTMLElement).click();
    expect(document.activeElement).toBe(input);
  });

  it('Kesinleştir… is aria-disabled with a described reason while there are errors', async () => {
    const { el, click, byText } = await setup(MANAGER, doc());
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    input.value = 'abc';
    input.dispatchEvent(new Event('input'));
    await click(byText('button', 'Taslağı kaydet')); // surfaces the error
    const post = byText('.aside-acts button', 'Kesinleştir…')!;
    expect(post.getAttribute('aria-disabled')).toBe('true');
    expect(post.getAttribute('aria-describedby')).toBe('why');
    expect(text(el.querySelector('#why'))).toBe('Önce 1 hatayı düzeltin.');
    await click(post);
    expect(el.querySelector('[role=alertdialog]')).toBeNull();
  });

  it('post dialog: alertdialog, Vazgeç focused, confirm disabled until the checkbox, one key, then the success alert', async () => {
    const posted = doc({ status: 'POSTED', postedAt: '2026-11-07T11:32:00Z', postedBy: { userId: '1', displayName: 'Mehmet Demir' } });
    const postOpeningBalance = vi.fn().mockResolvedValue({ value: posted, etag: '"v2"' });
    const { el, click, byText, settle, api } = await setup(MANAGER, doc(), '505', { postOpeningBalance });
    await click(byText('.aside-acts button', 'Kesinleştir…'));
    const dialog = el.ownerDocument.querySelector<HTMLElement>('[role=alertdialog]')!;
    expect(dialog.getAttribute('aria-modal')).toBe('true');
    expect(text(dialog.querySelector('h2'))).toBe('Açılış #505 kesinleştirilsin mi?');
    expect(text(dialog)).toContain('Bu işlem geri alınamaz.');
    expect(text(dialog)).toContain('1 pasif varyant (SKU-11) dahil.');
    expect(document.activeElement).toBe(byText('[role=alertdialog] button', 'Vazgeç'));
    const confirm = byText('[role=alertdialog] button', 'satırı kesinleştir')!;
    expect(text(confirm)).toBe('3 satırı kesinleştir');
    expect(confirm.getAttribute('aria-disabled')).toBe('true');
    await click(confirm);
    expect(postOpeningBalance).not.toHaveBeenCalled();
    const box = dialog.querySelector<HTMLInputElement>('input[type=checkbox]')!;
    box.click();
    await settle();
    expect(confirm.getAttribute('aria-disabled')).toBeNull();
    await click(confirm);
    expect(postOpeningBalance).toHaveBeenCalledTimes(1);
    expect(postOpeningBalance).toHaveBeenCalledWith(505, '"v1"', expect.any(String));
    expect(el.ownerDocument.querySelector('[role=alertdialog]')).toBeNull();
    expect(text(el.querySelector('h1'))).toBe('Açılış #505 Kesinleşti');
    const status = el.querySelector('[role=status].alert-ok')!;
    expect(text(status)).toContain('Açılış #505 kesinleşti.');
    expect(text(status)).toContain('3 açılış hareketi yazıldı');
    expect(el.querySelectorAll('.lines input')).toHaveLength(0);
    expect(api.replaceOpeningBalanceLines).not.toHaveBeenCalled();
  });

  it('Escape and Vazgeç close the dialog without posting', async () => {
    const { el, click, byText, settle, api } = await setup(MANAGER, doc());
    await click(byText('.aside-acts button', 'Kesinleştir…'));
    const dialog = el.ownerDocument.querySelector<HTMLElement>('[role=alertdialog]')!;
    dialog.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(el.ownerDocument.querySelector('[role=alertdialog]')).toBeNull();
    await click(byText('.aside-acts button', 'Kesinleştir…'));
    await click(byText('[role=alertdialog] button', 'Vazgeç'));
    expect(el.ownerDocument.querySelector('[role=alertdialog]')).toBeNull();
    expect(api.postOpeningBalance).not.toHaveBeenCalled();
  });

  it('OPENING_BALANCE_EXISTS: the dialog closes, an error banner explains, conflicting cells show a lock and Temizle', async () => {
    const postOpeningBalance = vi.fn().mockRejectedValue(problem(409, 'OPENING_BALANCE_EXISTS', { conflicts: [{ variantId: 10, location: 'WAREHOUSE' }] }));
    const { el, click, byText, settle } = await setup(MANAGER, doc(), '505', { postOpeningBalance });
    await click(byText('.aside-acts button', 'Kesinleştir…'));
    el.ownerDocument.querySelector<HTMLInputElement>('[role=alertdialog] input[type=checkbox]')!.click();
    await settle();
    await click(byText('[role=alertdialog] button', 'satırı kesinleştir'));
    expect(el.ownerDocument.querySelector('[role=alertdialog]')).toBeNull();
    expect(text(el.querySelector('.alert-error'))).toContain('Kesinleştirilemedi: bazı satırlar daha önce açılmış.');
    expect(text(el.querySelector('.alert-error'))).toContain('Hiçbir stok değişmedi.');
    expect(el.querySelector('#q-10-w')).toBeNull();
    expect(text(el.querySelector('.locked'))).toBe('Daha önce açılmış');
    expect(byText('.aside-acts button', 'Kesinleştir…')!.getAttribute('aria-disabled')).toBe('true');
    await click(byText('.lines button', 'Temizle'));
    expect(el.querySelector('.locked')).toBeNull();
    expect(el.querySelector<HTMLInputElement>('#q-10-w')!.value).toBe('');
  });

  it('STALE_VERSION: warn banner with "Güncel hali yükle" and "Satırlarımı kopyala"', async () => {
    const replaceOpeningBalanceLines = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, click, byText } = await setup(MANAGER, doc(), '505', { replaceOpeningBalanceLines });
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    input.value = '21';
    input.dispatchEvent(new Event('input'));
    await click(byText('button', 'Taslağı kaydet'));
    const banner = el.querySelector('.alert-warn')!;
    expect(banner.getAttribute('role')).toBe('alert');
    expect(text(banner)).toContain('Bu taslak siz düzenlerken başka bir oturumda değişti.');
    expect(text(banner)).toContain('Kaydedilmemiş 1 değişikliğiniz uygulanmadı.');
    expect(text(banner.querySelectorAll('button')[0])).toBe('Güncel hali yükle');
    expect(text(banner.querySelectorAll('button')[1])).toBe('Satırlarımı kopyala');
  });

  it('SERVICE_BUSY on save: banner with Tekrar dene', async () => {
    const replaceOpeningBalanceLines = vi.fn().mockRejectedValue(problem(503, 'SERVICE_BUSY'));
    const { el, click, byText, fixture } = await setup(MANAGER, doc(), '505', { replaceOpeningBalanceLines });
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    input.value = '21';
    input.dispatchEvent(new Event('input'));
    const started = byText('button', 'Taslağı kaydet')!;
    // the store pauses 1 s before its silent retry; shorten it through the component-provided instance
    (fixture.componentInstance as unknown as { store: { retryDelayMs: number } }).store.retryDelayMs = 0;
    await click(started);
    await new Promise((resolve) => setTimeout(resolve, 20));
    fixture.detectChanges();
    expect(replaceOpeningBalanceLines).toHaveBeenCalledTimes(2);
    expect(text(el.querySelector('.alert-info'))).toContain('Sunucu şu an yoğun, hiçbir şey kaydedilmedi.');
    expect(text(el.querySelector('.alert-info button'))).toBe('Tekrar dene');
  });

  it('a non-Manager sees a read-only draft: info alert, no inputs, no write actions', async () => {
    const { el } = await setup(READER, doc());
    expect(text(el.querySelector('[role=note]'))).toContain('Bu belgeyi yalnızca görüntüleyebilirsiniz.');
    expect(text(el.querySelector('[role=note]'))).toContain('Açılış stoğunu yalnızca Yönetici düzenler ve kesinleştirir.');
    expect(el.querySelectorAll('input')).toHaveLength(0);
    expect(el.querySelector('.entry')).toBeNull();
    expect(el.querySelector('.aside-acts')).toBeNull();
    expect(el.querySelector('.sticky-act')).toBeNull();
    const cells = Array.from(el.querySelectorAll('.lines tbody tr:first-child .ro-q')).map((c) => text(c));
    expect(cells).toEqual(['20', '1.200']);
    expect(text(el.querySelector('.lines tbody tr:nth-child(2)'))).toContain('35,5');
  });

  it('a POSTED document is read-only for the Manager too, with who and when', async () => {
    const posted = doc({ status: 'POSTED', postedAt: '2026-11-07T11:32:00Z', postedBy: { userId: '2', displayName: 'Ayşe Kaya' } });
    const { el } = await setup(MANAGER, posted);
    expect(text(el.querySelector('h1'))).toBe('Açılış #505 Kesinleşti');
    expect(text(el.querySelector('.page-sub'))).toContain('Ayşe Kaya');
    expect(text(el.querySelector('.page-sub'))).toContain('Kesinleştiren');
    expect(el.querySelectorAll('input')).toHaveLength(0);
    expect(el.querySelector('.aside-acts')).toBeNull();
    expect(el.querySelector('[role=note]')).toBeNull();
  });

  it('a CANCELLED document shows who cancelled it', async () => {
    const cancelled = doc({ status: 'CANCELLED', cancelledAt: '2026-11-07T11:32:00Z', cancelledBy: { userId: '2', displayName: 'Ayşe Kaya' } });
    const { el } = await setup(MANAGER, cancelled);
    expect(text(el.querySelector('h1'))).toBe('Açılış #505 İptal edildi');
    expect(text(el.querySelector('.page-sub'))).toContain('Ayşe Kaya');
    expect(text(el.querySelector('.page-sub'))).toContain('İptal eden');
  });

  it('"yeni" shows an empty editor for the Manager and no editor without the permission', async () => {
    const manager = await setup(MANAGER, doc(), 'yeni');
    expect(text(manager.el.querySelector('h1'))).toBe('Yeni açılış belgesi Taslak');
    expect(manager.el.querySelector('.entry')).not.toBeNull();
    expect(manager.el.querySelector<HTMLInputElement>('#e-vid')!.value).toBe('1234'); // ?varyant= prefill
    expect(text(manager.el.querySelector('.lines tbody'))).toContain('Henüz satır yok');
    expect(manager.api.getOpeningBalance).not.toHaveBeenCalled();
    expect(manager.el.querySelector('.aside-acts [aria-describedby=why]')).not.toBeNull();
    TestBed.resetTestingModule();
    const reader = await setup(READER, doc(), 'yeni');
    expect(reader.el.querySelector('.entry')).toBeNull();
    expect(reader.el.querySelector('.glass-card')).toBeNull();
    expect(text(reader.el.querySelector('[role=note]'))).toContain('yalnızca görüntüleyebilirsiniz');
  });

  it('entry bar: Varyant No lookup shows the variant strip, then Ekle adds a row with the unit', async () => {
    const stock = { onHand: '4.000', reserved: '0.000', available: '4.000' };
    const getVariant = vi.fn().mockResolvedValue({
      variantId: 77, sku: 'SKU-77', salesPrice: '1.00', isActive: true, unit: METRE,
      productFamily: { productFamilyId: 1, name: 'Galvaniz Tel', brand: null, category: { categoryId: 1, name: 'K' } },
      stock: { shelf: stock, warehouse: stock, inTransit: stock, total: '12.000' },
    });
    const { el, settle } = await setup(MANAGER, doc(), 'yeni', { getVariant });
    const vid = el.querySelector<HTMLInputElement>('#e-vid')!;
    vid.value = '77';
    vid.dispatchEvent(new Event('input'));
    vid.dispatchEvent(new Event('blur'));
    await settle();
    await settle();
    expect(getVariant).toHaveBeenCalledWith(77);
    expect(text(el.querySelector('#e-vid-h'))).toContain('Galvaniz Tel · SKU-77 · Metre, kesirli');
    expect(text(el.querySelector('#e-vid-h'))).toContain('Raf 4');
    expect(el.querySelector('#e-s')!.getAttribute('inputmode')).toBe('decimal');
    expect(el.querySelector('#e-vid-h')!.getAttribute('aria-live')).toBe('polite');
    const shelf = el.querySelector<HTMLInputElement>('#e-s')!;
    shelf.value = '35,5';
    shelf.dispatchEvent(new Event('input'));
    el.querySelector<HTMLFormElement>('form.entry')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await settle();
    await settle();
    expect(el.querySelector<HTMLInputElement>('#q-77-s')!.value).toBe('35,5');
    expect(text(el.querySelector('.lines tbody'))).toContain('Metre · kesirli');
  });

  it('404 / not found / error page states', async () => {
    const missing = await setup(MANAGER, problem(404, 'NOT_FOUND'));
    expect(text(missing.el.querySelector('[role=alert]'))).toContain('Belge bulunamadı.');
    expect(missing.el.querySelector('[role=alert] button')).toBeNull();
    TestBed.resetTestingModule();
    const invalid = await setup(MANAGER, doc(), 'abc');
    expect(text(invalid.el.querySelector('[role=alert]'))).toContain('Geçersiz belge numarası.');
    TestBed.resetTestingModule();
    const broken = await setup(MANAGER, new NetworkError());
    expect(text(broken.el.querySelector('[role=alert]'))).toContain('Belge yüklenemedi.');
    expect(text(broken.el.querySelector('[role=alert] button'))).toBe('Tekrar dene');
  });

  it('leave guard asks only when there are unsaved edits', async () => {
    const { fixture, el, settle } = await setup(MANAGER, doc());
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const component = fixture.componentInstance;
    const guard = () => TestBed.runInInjectionContext(() => unsavedGuard(component, null as never, null as never, null as never));
    expect(guard()).toBe(true);
    expect(confirmSpy).not.toHaveBeenCalled();
    const input = el.querySelector<HTMLInputElement>('#q-10-s')!;
    input.value = '21';
    input.dispatchEvent(new Event('input'));
    await settle();
    expect(guard()).toBe(false);
    expect(confirmSpy).toHaveBeenCalledWith(UNSAVED_MESSAGE);
    confirmSpy.mockReturnValue(true);
    expect(guard()).toBe(true);
    confirmSpy.mockRestore();
  });

  it('cancel draft: confirm dialog states nothing is deleted, then sends cancel', async () => {
    const cancelOpeningBalance = vi.fn().mockResolvedValue({ value: doc({ status: 'CANCELLED', cancelledAt: '2026-11-07T11:32:00Z', cancelledBy: { userId: '1', displayName: 'Mehmet Demir' } }), etag: '"v2"' });
    const { el, click, byText } = await setup(MANAGER, doc(), '505', { cancelOpeningBalance });
    await click(byText('.aside-acts button', 'Taslağı iptal et'));
    const dialog = el.ownerDocument.querySelector('[role=alertdialog]')!;
    expect(text(dialog)).toContain('Taslak iptal edilsin mi?');
    expect(text(dialog)).toContain('Belge silinmez, "İptal edildi" olarak saklanır. Stok değişmez.');
    await click(byText('[role=alertdialog] button', 'Taslağı iptal et'));
    expect(cancelOpeningBalance).toHaveBeenCalledWith(505, '"v1"');
    expect(text(el.querySelector('h1'))).toBe('Açılış #505 İptal edildi');
  });
});
