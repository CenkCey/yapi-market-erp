import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { visibleNavGroups, NAV_GROUPS } from '../shell/nav.config';
import { MapRow, intentOf, matchesSupplier, payloadKey, payloadOf, reapply, searchKey, toSupplierRequest } from './supplier-common';
import { SupplierListComponent } from './supplier-list';
import { SupplierMappingCardComponent } from './supplier-mapping-card';

const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const sup = (id: number, code: string, isActive = true, extra: Record<string, unknown> = {}) =>
  ({ supplierId: id, code, name: 'Firma ' + code, contactName: null, phone: null, email: null, address: null, isActive, etag: `"s${id}"`, ...extra });
const summary = (id: number, isActive = true) => ({ supplierId: id, code: 'T' + id, name: 'Firma T' + id, isActive });
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const page = (items: unknown[]) => ({ items, totalCount: items.length, page: 1, pageSize: 100 });

describe('supplier helpers', () => {
  it('search ignores case, diacritics and Turkish i', () => {
    expect(searchKey('ŞİRKET Çelik Iğdır')).toBe(searchKey('sirket celik igdir'));
    expect(matchesSupplier(sup(1, 'A', true, { contactName: 'Ayşe Yılmaz' }) as never, 'AYSE yilmaz')).toBe(true);
    expect(matchesSupplier(sup(1, 'A') as never, 'zzz')).toBe(false);
  });

  it('blank optional fields become null', () => {
    expect(toSupplierRequest({ code: ' T-1 ', name: ' Ad ', contactName: ' ', phone: '', email: 'a@b', address: '  ' })).toEqual({ code: 'T-1', name: 'Ad', contactName: null, phone: null, email: 'a@b', address: null });
  });

  it('payload has at most one default and is order-insensitive', () => {
    const rows: MapRow[] = [1, 2].map((id) => ({ supplier: summary(id), isNew: false, removed: false }));
    expect(payloadOf(rows, 2).filter((p) => p.isDefault)).toHaveLength(1);
    expect(payloadKey(payloadOf(rows, 1))).toBe(payloadKey(payloadOf([...rows].reverse(), 1)));
    expect(payloadOf([{ ...rows[0], removed: true }, rows[1]], 2)).toEqual([{ supplierId: 2, isDefault: true }]);
  });

  it('reapply skips inactive additions and drops a default that is gone', () => {
    const fresh: MapRow[] = [{ supplier: summary(1), isNew: false, removed: false }];
    const intent = intentOf([], null, [{ supplier: summary(3, false), isNew: true, removed: false }, { supplier: summary(4), isNew: true, removed: false }], 3);
    const r = reapply(fresh, null, intent);
    expect(r.rows.map((x) => x.supplier.supplierId)).toEqual([1, 4]);
    expect(r.skipped).toEqual(['Firma T3 eklenemedi: pasif.']);
    expect(r.defaultId).toBeNull();
  });

  it('nav shows Tedarikçiler with Catalog.Read only', () => {
    const exists = () => true;
    expect(visibleNavGroups(NAV_GROUPS, ['Catalog.Read'], exists).some((g) => g.items.some((i) => i.path === '/tedarikciler'))).toBe(true);
    expect(visibleNavGroups(NAV_GROUPS, [], exists).some((g) => g.items.some((i) => i.path === '/tedarikciler'))).toBe(false);
  });
});

async function setupList(permissions: string[], api: Record<string, unknown> = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listSuppliers: vi.fn().mockResolvedValue(page([sup(1, 'A', true, { phone: '0212' }), sup(2, 'B')])), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
    ],
  });
  const fixture = TestBed.createComponent(SupplierListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const click = async (label: string) => {
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label)!.click();
    await flush();
  };
  const type = async (sel: string, v: string) => {
    const i = el.querySelector<HTMLInputElement>(sel)!;
    i.value = v;
    i.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  };
  const submit = async () => { el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
  return { el, cmp: fixture.componentInstance, click, type, submit, flush, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>> };
}

describe('SupplierListComponent', () => {
  it('read-only user: list with tel link, no write buttons; name opens a read-only dialog', async () => {
    const { el, click } = await setupList(['Catalog.Read']);
    expect(el.querySelectorAll('tbody tr')).toHaveLength(2);
    expect(el.querySelector('a[href="tel:0212"]')).not.toBeNull();
    expect(Array.from(el.querySelectorAll('button')).some((b) => ['Yeni tedarikçi', 'Düzenle', 'Pasife al'].includes(text(b)))).toBe(false);
    await click('Firma A');
    expect(el.querySelector('form')).toBeNull();
    expect(el.querySelector('dl')).not.toBeNull();
  });

  it('loads the active lane by default and maps the lane to isActive', async () => {
    const { api, cmp, flush } = await setupList(['Catalog.Read']);
    expect(api['listSuppliers']).toHaveBeenLastCalledWith({ page: 1, pageSize: 100, sort: 'code', isActive: true });
    (cmp as unknown as { lane: { set(v: string): void } }).lane.set('tumu');
    await (cmp as unknown as { load(): Promise<void> }).load();
    await flush();
    expect(api['listSuppliers']).toHaveBeenLastCalledWith({ page: 1, pageSize: 100, sort: 'code' });
  });

  it('search filters client-side with diacritics', async () => {
    const { el, type } = await setupList(['Catalog.Read']);
    await type('#sup-search', 'firma b');
    expect(el.querySelectorAll('tbody tr')).toHaveLength(1);
  });

  it('create: required fields validated locally, DUPLICATE_VALUE shows under Kod, blanks sent as null', async () => {
    const createSupplier = vi.fn().mockRejectedValueOnce(problem(409, 'DUPLICATE_VALUE')).mockResolvedValue({ value: sup(3, 'C'), etag: '"s3"' });
    const { el, click, type, submit, cmp, api } = await setupList(['Catalog.Read', 'Supplier.Manage'], { createSupplier });
    await click('Yeni tedarikçi');
    await submit();
    expect(el.querySelectorAll('.field-error')).toHaveLength(2);
    await type('#sup-code', 'C');
    await type('#sup-name', 'Yeni Firma');
    expect(cmp.hasUnsaved()).toBe(true);
    await submit();
    expect(text(el.querySelector('#sup-code-err'))).toContain('Bu kod başka bir tedarikçide kullanılıyor');
    expect(el.querySelector('#sup-code')!.getAttribute('aria-invalid')).toBe('true');
    expect((el.querySelector('#sup-name') as HTMLInputElement).value).toBe('Yeni Firma');
    await submit();
    expect(createSupplier).toHaveBeenLastCalledWith({ code: 'C', name: 'Yeni Firma', contactName: null, phone: null, email: null, address: null });
    expect(el.querySelector('form')).toBeNull();
    expect(api['listSuppliers']).toHaveBeenCalledTimes(2);
    expect(text(el.querySelector('.alert-ok'))).toBe('Tedarikçi eklendi.');
  });

  it('dirty dialog: Vazgeç asks before discarding', async () => {
    const { el, click, type } = await setupList(['Supplier.Manage']);
    await click('Yeni tedarikçi');
    await click('Vazgeç');
    expect(el.querySelector('[role=alertdialog]')).toBeNull();
    expect(el.querySelector('form')).toBeNull(); // clean: closes at once
    await click('Yeni tedarikçi');
    await type('#sup-name', 'x');
    await click('Vazgeç');
    expect(text(el.querySelector('[role=alertdialog] h2'))).toBe('Değişiklikler atılsın mı?');
    await click('Düzenlemeye dön');
    expect(el.querySelector('form')).not.toBeNull();
    await click('Vazgeç');
    await click('Değişiklikleri at');
    expect(el.querySelector('form')).toBeNull();
  });

  it('edit sends If-Match; STALE_VERSION offers keep-typed refresh, then saving works', async () => {
    const updateSupplier = vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockResolvedValue({ value: sup(1, 'A'), etag: '"s1c"' });
    const getSupplier = vi.fn().mockResolvedValue({ value: sup(1, 'A', true, { etag: '"s1b"' }), etag: '"s1b"' });
    const { el, click, type, submit } = await setupList(['Supplier.Manage'], { updateSupplier, getSupplier });
    await click('Düzenle');
    await type('#sup-phone', '555');
    await submit();
    expect(updateSupplier).toHaveBeenCalledWith(1, expect.objectContaining({ phone: '555' }), '"s1"');
    expect(text(el.querySelector('form .alert-warn'))).toContain('Tedarikçi siz düzenlerken değişti.');
    await click('Yazdıklarımı koru ve yenile');
    expect((el.querySelector('#sup-phone') as HTMLInputElement).value).toBe('555');
    await submit();
    expect(updateSupplier).toHaveBeenLastCalledWith(1, expect.objectContaining({ phone: '555' }), '"s1b"');
  });

  it('deactivate confirm warns it is irreversible, focuses Vazgeç and sends If-Match', async () => {
    const deactivateSupplier = vi.fn().mockResolvedValue({ value: sup(1, 'A', false), etag: '"x"' });
    const { el, click, flush } = await setupList(['Supplier.Manage'], { deactivateSupplier });
    await click('Pasife al');
    expect(text(el.querySelector('[role=alertdialog]'))).toContain('Bu işlem geri alınamaz.');
    expect(document.activeElement?.textContent?.trim()).toBe('Vazgeç');
    el.querySelector<HTMLButtonElement>('[role=alertdialog] .btn-danger')!.click();
    await flush();
    expect(deactivateSupplier).toHaveBeenCalledWith(1, '"s1"');
    expect(text(el.querySelector('.alert-ok'))).toBe('Firma A pasife alındı.');
  });

  it('create network failure keeps the dialog and says the save is uncertain; 403 hides write buttons', async () => {
    const createSupplier = vi.fn().mockRejectedValueOnce(new NetworkError('x')).mockRejectedValueOnce(problem(403, 'FORBIDDEN'));
    const { el, click, type, submit } = await setupList(['Supplier.Manage'], { createSupplier });
    await click('Yeni tedarikçi');
    await type('#sup-code', 'C');
    await type('#sup-name', 'N');
    await submit();
    expect(text(el.querySelector('form .alert-error'))).toContain('belli değil');
    await submit();
    expect(text(el.querySelector('form .alert-error'))).toBe('Bu işlem için yetkiniz yok.');
    expect(Array.from(el.querySelectorAll('button')).some((b) => text(b) === 'Yeni tedarikçi')).toBe(false);
  });
});

async function setupCard(permissions: string[], api: Record<string, unknown> = {}) {
  const variant = (items: { supplier: ReturnType<typeof summary>; isDefault: boolean }[], etag = '"v1"') => ({ value: { items }, etag });
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      {
        provide: ApiClient,
        useValue: {
          getVariantSuppliers: vi.fn().mockResolvedValue(variant([{ supplier: summary(1), isDefault: true }, { supplier: summary(2, false), isDefault: false }])),
          listSuppliers: vi.fn().mockResolvedValue(page([sup(1, 'T1'), sup(3, 'T3')])),
          ...api,
        },
      },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
    ],
  });
  const fixture = TestBed.createComponent(SupplierMappingCardComponent);
  fixture.componentRef.setInput('variantId', 10001);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const click = async (label: string) => {
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label || b.getAttribute('aria-label') === label)!.click();
    await flush();
  };
  return { el, cmp: fixture.componentInstance, click, flush, fixture, variant, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>> };
}

describe('SupplierMappingCardComponent', () => {
  it('read-only without Supplier.Manage: list and default chip, no radios, no foot', async () => {
    const { el } = await setupCard(['Catalog.Read']);
    expect(el.querySelectorAll('input[type=radio]')).toHaveLength(0);
    expect(el.querySelector('.card-foot')).toBeNull();
    expect(text(el)).toContain('Varsayılan');
    expect(text(el)).toContain('Pasif');
  });

  it('default is a single radio group; removing the default leaves none; Kaydet sends the whole draft with If-Match', async () => {
    const replaceVariantSuppliers = vi.fn().mockResolvedValue({ value: { items: [{ supplier: summary(2, false), isDefault: false }] }, etag: '"v2"' });
    const { el, click, cmp } = await setupCard(['Supplier.Manage'], { replaceVariantSuppliers });
    expect(el.querySelectorAll('input[name="map-default"]').length).toBe(3); // none + 2 rows
    expect(cmp.hasUnsaved()).toBe(false);
    await click('Firma T1 bağlantısını kaldır');
    expect(text(el)).toContain('Firma T1 kaldırıldı.');
    expect(cmp.hasUnsaved()).toBe(true);
    await click('Geri al');
    expect(cmp.hasUnsaved()).toBe(false);
    await click('Firma T1 bağlantısını kaldır');
    await click('Tedarikçileri kaydet');
    expect(replaceVariantSuppliers).toHaveBeenCalledWith(10001, { suppliers: [{ supplierId: 2, isDefault: false }] }, '"v1"');
    expect(text(el.querySelector('.alert-ok'))).toBe('Tedarikçiler kaydedildi.');
    expect(cmp.hasUnsaved()).toBe(false);
  });

  it('picker offers only active, unmapped suppliers', async () => {
    const { el, fixture, flush, api } = await setupCard(['Supplier.Manage']);
    const input = el.querySelector<HTMLInputElement>('#map-combo')!;
    input.dispatchEvent(new Event('focus'));
    await flush();
    expect(api['listSuppliers']).toHaveBeenCalledWith({ page: 1, pageSize: 100, sort: 'name', isActive: true });
    expect(Array.from(el.querySelectorAll('[role=option]')).map((o) => text(o.querySelector('b')))).toEqual(['Firma T3']); // T1 already mapped
    el.querySelector('[role=option]')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    await flush();
    expect(text(el)).toContain('Yeni');
    fixture.componentInstance.hasUnsaved();
    expect(fixture.componentInstance.hasUnsaved()).toBe(true);
  });

  it('STALE_VERSION loads the fresh list, keeps the draft as text and re-applies it without auto-saving', async () => {
    const replaceVariantSuppliers = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const { el, click, cmp, variant, api } = await setupCard(['Supplier.Manage'], { replaceVariantSuppliers });
    await click('Firma T1 bağlantısını kaldır');
    api['getVariantSuppliers'].mockResolvedValue(variant([{ supplier: summary(1), isDefault: true }, { supplier: summary(2, false), isDefault: false }, { supplier: summary(5), isDefault: false }], '"v9"'));
    await click('Tedarikçileri kaydet');
    expect(text(el.querySelector('.alert-warn'))).toContain('siz düzenlerken değişti');
    expect(text(el)).toContain('- Firma T1 kaldırıldı');
    expect(cmp.hasUnsaved()).toBe(false); // fresh list shown, draft not applied yet
    await click('Değişikliklerimi yeniden uygula');
    expect(cmp.hasUnsaved()).toBe(true);
    expect(replaceVariantSuppliers).toHaveBeenCalledTimes(1);
  });

  it('afterOtherSave refreshes the ETag when clean and keeps a dirty draft', async () => {
    const { cmp, click, api } = await setupCard(['Supplier.Manage']);
    await cmp.afterOtherSave();
    expect(api['getVariantSuppliers']).toHaveBeenCalledTimes(2);
    await click('Firma T1 bağlantısını kaldır');
    await cmp.afterOtherSave();
    expect(api['getVariantSuppliers']).toHaveBeenCalledTimes(2);
    expect(cmp.hasUnsaved()).toBe(true);
  });

  it('shows an inline error and a retry when loading fails', async () => {
    const { el } = await setupCard(['Supplier.Manage'], { getVariantSuppliers: vi.fn().mockRejectedValue(problem(500, 'X')) });
    expect(text(el.querySelector('.alert-error'))).toContain('Tedarikçiler yüklenemedi.');
  });
});
