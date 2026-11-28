import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { describeCatalogFailure, fieldMessage, normalizeMoney } from './catalog-common';
import { unsavedGuard } from '../app.routes';
import { FamilyFormComponent } from './family-form';
import { VariantFormComponent } from './variant-form';

const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const page = <T>(items: T[]) => ({ items, totalCount: items.length, page: 1, pageSize: 100 });
const CATEGORY = { categoryId: 1, name: 'Boya', etag: '"c"', attributes: [] as unknown[] };
const SHELVES = [{ shelfId: 1, code: 'A-1', name: 'Boya rafı', isActive: true, etag: '"s1"' }, { shelfId: 2, code: 'B-2', name: 'Eski raf', isActive: false, etag: '"s2"' }];
const MANAGER = ['Catalog.Read', 'Catalog.Manage'];
const familyDetail = { productFamilyId: 7, name: 'Boya', brand: null, category: { categoryId: 1, name: 'Boya' }, etag: '"f1"' };
const variantDetail = (isActive = true) => ({
  variantId: 10001, sku: 'B-1', salesPrice: '125.50', isActive,
  unit: { unitId: 2, code: 'ADT', name: 'Adet', allowsFractionalQuantity: false },
  productFamily: { productFamilyId: 7, name: 'Boya', brand: null, category: { categoryId: 1, name: 'Boya' } },
});

function configure(permissions: string[], api: Record<string, unknown>, params: Record<string, string>) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listCategories: vi.fn().mockResolvedValue(page([{ categoryId: 1, name: 'Boya' }])), listBrands: vi.fn().mockResolvedValue(page([])), getCategory: vi.fn().mockResolvedValue({ value: CATEGORY, etag: '"c"' }), listShelves: vi.fn().mockResolvedValue(page(SHELVES)), listVariantShelfAssignments: vi.fn().mockResolvedValue({ items: [] }), listUnits: vi.fn().mockResolvedValue(page([{ unitId: 2, code: 'ADT', name: 'Adet' }])), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap(params)) } },
    ],
  });
}
async function mount<T>(type: new () => T) {
  const fixture = TestBed.createComponent(type);
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, el: fixture.nativeElement as HTMLElement, cmp: fixture.componentInstance as T & { hasUnsaved(): boolean } };
}
async function type(fixture: { detectChanges(): void; whenStable(): Promise<unknown> }, el: HTMLElement, selector: string, value: string, event = 'input') {
  const input = el.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
  input.value = value;
  input.dispatchEvent(new Event(event));
  fixture.detectChanges();
}
async function submit(fixture: { detectChanges(): void; whenStable(): Promise<unknown> }, el: HTMLElement) {
  el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
  await fixture.whenStable();
  fixture.detectChanges();
}
const text = (el: Element | null) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('catalog-common', () => {
  it('normalizes money as a string and rejects zero or bad input', () => {
    expect(normalizeMoney('125,5')).toBe('125.50');
    expect(normalizeMoney('7')).toBe('7.00');
    expect(normalizeMoney('0.00')).toBeNull();
    expect(normalizeMoney('1.234')).toBeNull();
    expect(normalizeMoney('-3')).toBeNull();
    expect(normalizeMoney('')).toBeNull();
  });
  it('maps catalog conflict codes', () => {
    expect(describeCatalogFailure(problem(409, 'DUPLICATE_VALUE')).conflict).toBe('duplicate');
    expect(describeCatalogFailure(problem(409, 'STALE_VERSION')).conflict).toBe('stale');
    expect(describeCatalogFailure(problem(428, 'PRECONDITION_REQUIRED')).conflict).toBe('stale');
    expect(describeCatalogFailure(problem(409, 'IN_USE')).conflict).toBe('inUse');
    expect(describeCatalogFailure(problem(403, 'FORBIDDEN')).kind).toBe('forbidden');
  });
  it('finds field messages case-insensitively', () => {
    expect(fieldMessage({ Sku: ['x'] }, 'sku')).toBe('x');
    expect(fieldMessage({}, 'sku')).toBeNull();
  });
});

describe('FamilyFormComponent', () => {
  it('hides the form without Catalog.Manage', async () => {
    configure(['Catalog.Read'], {}, { familyId: 'yeni' });
    const { el } = await mount(FamilyFormComponent);
    expect(el.querySelector('form')).toBeNull();
    expect(text(el.querySelector('.alert'))).toContain('Yetkiniz yok');
  });

  it('validates locally, creates the inline brand first, then the family, and goes to variant add', async () => {
    const createBrand = vi.fn().mockResolvedValue({ value: { brandId: 5, name: 'Dyo', etag: '"b"' }, etag: '"b"' });
    const createProductFamily = vi.fn().mockResolvedValue({ value: { ...familyDetail, productFamilyId: 8 }, etag: '"f"', location: null });
    configure(MANAGER, { createBrand, createProductFamily }, { familyId: 'yeni' });
    const { fixture, el, cmp } = await mount(FamilyFormComponent);
    await submit(fixture, el);
    expect(el.querySelectorAll('.field-error')).toHaveLength(2);
    expect(createProductFamily).not.toHaveBeenCalled();

    await type(fixture, el, '#fam-name', ' Boya ');
    await type(fixture, el, '#fam-cat', '1', 'change');
    el.querySelector<HTMLButtonElement>('.field .btn-sm')!.click();
    fixture.detectChanges();
    await type(fixture, el, '#fam-newbrand', 'Dyo');
    expect(cmp.hasUnsaved()).toBe(true);
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await submit(fixture, el);
    expect(createBrand).toHaveBeenCalledWith({ name: 'Dyo' });
    expect(createProductFamily).toHaveBeenCalledWith({ name: 'Boya', categoryId: 1, brandId: 5 });
    expect(navigate).toHaveBeenCalledWith(['/urunler/aile', 8, 'varyant', 'yeni']);
    expect(cmp.hasUnsaved()).toBe(false);
  });

  it('shows a duplicate conflict and sends If-Match on edit; stale offers a reload', async () => {
    const updateProductFamily = vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockResolvedValue({ value: familyDetail, etag: '"f2"' });
    configure(MANAGER, { getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f1"' }), updateProductFamily }, { familyId: '7' });
    const { fixture, el, cmp } = await mount(FamilyFormComponent);
    expect(cmp.hasUnsaved()).toBe(false);
    await type(fixture, el, '#fam-name', 'Boya 2');
    await submit(fixture, el);
    expect(updateProductFamily).toHaveBeenCalledWith(7, { name: 'Boya 2', categoryId: 1, brandId: null }, '"f1"');
    expect(text(el.querySelector('#form-error'))).toContain('Güncel hali yükle');
  });
});

describe('VariantFormComponent', () => {
  it('rejects a bad price locally and sends the price as a string on create', async () => {
    const createVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v"', location: null });
    configure(MANAGER, { getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f"' }), createVariant }, { familyId: '7' });
    const { fixture, el } = await mount(VariantFormComponent);
    await type(fixture, el, '#var-sku', 'B-1');
    await type(fixture, el, '#var-unit', '2', 'change');
    await type(fixture, el, '#var-price', '0');
    await submit(fixture, el);
    expect(text(el.querySelector('#var-price-err'))).toContain('sıfırdan büyük');
    expect(createVariant).not.toHaveBeenCalled();
    await type(fixture, el, '#var-price', '125,5');
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await submit(fixture, el);
    expect(createVariant).toHaveBeenCalledWith(7, { sku: 'B-1', unitId: 2, salesPrice: '125.50', attributeValues: [] });
    expect(navigate).toHaveBeenCalledWith(['/urunler', 10001]);
  });

  it('maps server 400 field errors and a duplicate SKU onto the form', async () => {
    const createVariant = vi.fn().mockRejectedValueOnce(problem(400, 'VALIDATION_FAILED', { errors: { Sku: ['SKU çok uzun.'] } })).mockRejectedValue(problem(409, 'DUPLICATE_VALUE'));
    configure(MANAGER, { getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f"' }), createVariant }, { familyId: '7' });
    const { fixture, el } = await mount(VariantFormComponent);
    await type(fixture, el, '#var-sku', 'B-1');
    await type(fixture, el, '#var-unit', '2', 'change');
    await type(fixture, el, '#var-price', '10');
    await submit(fixture, el);
    expect(text(el.querySelector('#var-sku-err'))).toContain('SKU çok uzun.');
    await submit(fixture, el);
    expect(text(el.querySelector('#form-error'))).toContain('zaten kayıtlı');
  });

  it('edits with the ETag, then deactivates with the fresh ETag after confirm', async () => {
    const updateVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v2"' });
    const deactivateVariant = vi.fn().mockResolvedValue({ value: variantDetail(false), etag: '"v3"' });
    configure(MANAGER, { getVariantVersioned: vi.fn().mockResolvedValue({ value: { ...variantDetail(), stock: {} }, etag: '"v1"' }), updateVariant, deactivateVariant }, { variantId: '10001' });
    const { fixture, el } = await mount(VariantFormComponent);
    expect((el.querySelector('#var-price') as HTMLInputElement).value).toBe('125.50');
    await type(fixture, el, '#var-price', '130');
    await submit(fixture, el);
    expect(updateVariant).toHaveBeenCalledWith(10001, { sku: 'B-1', unitId: 2, salesPrice: '130.00', attributeValues: [] }, '"v1"');
    const byText = (root: ParentNode, label: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find((b) => text(b) === label)!;
    byText(el, 'Pasife al').click();
    fixture.detectChanges();
    byText(el.querySelector('.modal')!, 'Pasife al').click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(deactivateVariant).toHaveBeenCalledWith(10001, '"v2"');
    expect(text(el.querySelector('.badge'))).toBe('Pasif');
  });
});

describe('catalog form extras', () => {
  const familyApi = (extra: Record<string, unknown>) => ({ getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f1"' }), ...extra });
  const variantApi = (extra: Record<string, unknown>) => ({ getVariantVersioned: vi.fn().mockResolvedValue({ value: { ...variantDetail(), stock: {} }, etag: '"v1"' }), ...extra });

  it('shows IN_USE and 428 (reload prompt) on variant submit', async () => {
    const updateVariant = vi.fn().mockRejectedValueOnce(problem(409, 'IN_USE')).mockRejectedValue(problem(428, 'PRECONDITION_REQUIRED'));
    configure(MANAGER, variantApi({ updateVariant }), { variantId: '10001' });
    const { fixture, el } = await mount(VariantFormComponent);
    await submit(fixture, el);
    expect(text(el.querySelector('#form-error'))).toContain('çakışıyor');
    await submit(fixture, el);
    expect(text(el.querySelector('#form-error'))).toContain('Güncel hali yükle');
  });

  it('maps server 400 field errors on the family form', async () => {
    const updateProductFamily = vi.fn().mockRejectedValue(problem(400, 'VALIDATION_FAILED', { errors: { name: ['Ad çok uzun.'], categoryId: ['Kategori yok.'] } }));
    configure(MANAGER, familyApi({ updateProductFamily }), { familyId: '7' });
    const { fixture, el } = await mount(FamilyFormComponent);
    await submit(fixture, el);
    expect(text(el.querySelector('#fam-name-err'))).toContain('Ad çok uzun.');
    expect(text(el.querySelector('#fam-cat-err'))).toContain('Kategori yok.');
  });

  it('keeps the variant active when the deactivate confirm is cancelled, and activates a passive one', async () => {
    const deactivateVariant = vi.fn();
    const activateVariant = vi.fn().mockResolvedValue({ value: variantDetail(true), etag: '"v2"' });
    configure(MANAGER, variantApi({ deactivateVariant, activateVariant }), { variantId: '10001' });
    const { fixture, el } = await mount(VariantFormComponent);
    const byText = (root: ParentNode, label: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find((b) => text(b) === label)!;
    byText(el, 'Pasife al').click();
    fixture.detectChanges();
    byText(el.querySelector('.modal')!, 'Vazgeç').click();
    fixture.detectChanges();
    expect(el.querySelector('.modal')).toBeNull();
    expect(deactivateVariant).not.toHaveBeenCalled();

    TestBed.resetTestingModule();
    configure(MANAGER, variantApi({ activateVariant, getVariantVersioned: vi.fn().mockResolvedValue({ value: { ...variantDetail(false), stock: {} }, etag: '"v1"' }) }), { variantId: '10001' });
    const passive = await mount(VariantFormComponent);
    byText(passive.el, 'Aktif et').click();
    await passive.fixture.whenStable();
    expect(activateVariant).toHaveBeenCalledWith(10001, '"v1"');
  });

  it('guard: clean page leaves silently, dirty page asks first', async () => {
    configure(MANAGER, variantApi({}), { variantId: '10001' });
    const { fixture, el, cmp } = await mount(VariantFormComponent);
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const run = () => (unsavedGuard as unknown as (c: unknown) => Promise<boolean>)(cmp);
    expect(await run()).toBe(true);
    expect(confirm).not.toHaveBeenCalled();
    await type(fixture, el, '#var-sku', 'X-9');
    expect(cmp.hasUnsaved()).toBe(true);
    expect(await run()).toBe(false);
    expect(confirm).toHaveBeenCalledTimes(1);
  });

  it('does not recreate the brand when the family create fails and is retried', async () => {
    const createBrand = vi.fn().mockResolvedValue({ value: { brandId: 5, name: 'Dyo', etag: '"b"' }, etag: '"b"' });
    const createProductFamily = vi.fn().mockRejectedValueOnce(problem(409, 'DUPLICATE_VALUE')).mockResolvedValue({ value: { ...familyDetail, productFamilyId: 8 }, etag: '"f"', location: null });
    configure(MANAGER, { createBrand, createProductFamily }, { familyId: 'yeni' });
    const { fixture, el } = await mount(FamilyFormComponent);
    await type(fixture, el, '#fam-name', 'Boya');
    await type(fixture, el, '#fam-cat', '1', 'change');
    el.querySelector<HTMLButtonElement>('.field .btn-sm')!.click();
    fixture.detectChanges();
    await type(fixture, el, '#fam-newbrand', 'Dyo');
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await submit(fixture, el);
    await submit(fixture, el);
    expect(createBrand).toHaveBeenCalledTimes(1);
    expect(createProductFamily).toHaveBeenLastCalledWith({ name: 'Boya', categoryId: 1, brandId: 5 });
  });

  it('hides the variant form without Catalog.Manage', async () => {
    configure(['Catalog.Read'], {}, { familyId: '7' });
    const { el } = await mount(VariantFormComponent);
    expect(el.querySelector('form')).toBeNull();
    expect(text(el.querySelector('.alert'))).toContain('Yetkiniz yok');
  });
});

describe('variant attribute values', () => {
  const defs = [
    { attributeDefinitionId: 11, categoryId: 1, key: 'renk', name: 'Renk', type: 'OPTION', isRequired: true, etag: '"a"', options: [{ optionId: 1, value: 'Beyaz', isActive: true }, { optionId: 2, value: 'Eski', isActive: false }] },
    { attributeDefinitionId: 12, categoryId: 1, key: 'agirlik', name: 'Ağırlık', type: 'NUMBER', isRequired: false, etag: '"a"', options: [] },
    { attributeDefinitionId: 13, categoryId: 1, key: 'su', name: 'Suya dayanıklı', type: 'BOOLEAN', isRequired: false, etag: '"a"', options: [] },
    { attributeDefinitionId: 14, categoryId: 1, key: 'not', name: 'Not', type: 'TEXT', isRequired: false, etag: '"a"', options: [] },
  ];
  const getCategory = vi.fn().mockResolvedValue({ value: { ...CATEGORY, attributes: defs }, etag: '"c"' });
  const family = { getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f"' }), getCategory };

  async function fillBasics(fixture: Parameters<typeof type>[0], el: HTMLElement) {
    await type(fixture, el, '#var-sku', 'B-1');
    await type(fixture, el, '#var-unit', '2', 'change');
    await type(fixture, el, '#var-price', '10');
  }

  it('renders per-type inputs with only active options, blocks a missing required value, then sends typed values', async () => {
    const createVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v"', location: null });
    configure(MANAGER, { ...family, createVariant }, { familyId: '7' });
    const { fixture, el } = await mount(VariantFormComponent);
    expect(Array.from(el.querySelectorAll('#attr-11 option')).map((o) => text(o))).toEqual(['Seçin…', 'Beyaz']);
    expect(text(el.querySelector('label[for="attr-11"]'))).toContain('zorunlu');
    await fillBasics(fixture, el);
    await submit(fixture, el);
    expect(createVariant).not.toHaveBeenCalled();
    expect(text(el.querySelector('#attr-11')!.parentElement!.querySelector('.field-error'))).toContain('zorunlu');

    await type(fixture, el, '#attr-11', '1', 'change');
    await type(fixture, el, '#attr-12', '2,5');
    await type(fixture, el, '#attr-13', 'true', 'change');
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await submit(fixture, el);
    expect(createVariant).toHaveBeenCalledWith(7, {
      sku: 'B-1', unitId: 2, salesPrice: '10.00',
      attributeValues: [
        { attributeDefinitionId: 11, optionId: 1, value: null },
        { attributeDefinitionId: 12, optionId: null, value: '2.5' },
        { attributeDefinitionId: 13, optionId: null, value: 'true' },
      ],
    });
  });

  it('maps server attributeValues[i] errors to the right field', async () => {
    const createVariant = vi.fn().mockRejectedValue(problem(400, 'VALIDATION_FAILED', { errors: { 'attributeValues[1].value': ['Sayı geçersiz.'] } }));
    configure(MANAGER, { ...family, createVariant }, { familyId: '7' });
    const { fixture, el } = await mount(VariantFormComponent);
    await fillBasics(fixture, el);
    await type(fixture, el, '#attr-11', '1', 'change');
    await type(fixture, el, '#attr-12', '3');
    await submit(fixture, el);
    expect(text(el.querySelector('#attr-12')!.parentElement!.querySelector('.field-error'))).toContain('Sayı geçersiz.');
  });

  it('edit: seeds stored values, leaves a deactivated stored option empty, and sends the complete set', async () => {
    const updateVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v2"' });
    const stored = [
      { attributeDefinitionId: 11, key: 'renk', name: 'Renk', type: 'OPTION', optionId: 2, value: 'Eski' },
      { attributeDefinitionId: 14, key: 'not', name: 'Not', type: 'TEXT', optionId: null, value: 'abc' },
    ];
    configure(MANAGER, { getCategory, getVariantVersioned: vi.fn().mockResolvedValue({ value: { ...variantDetail(), stock: {}, attributeValues: stored }, etag: '"v1"' }), updateVariant }, { variantId: '10001' });
    const { fixture, el } = await mount(VariantFormComponent);
    expect((el.querySelector('#attr-14') as HTMLInputElement).value).toBe('abc');
    expect((el.querySelector('#attr-11') as HTMLSelectElement).value).toBe('');
    await submit(fixture, el);
    expect(updateVariant).not.toHaveBeenCalled();
    await type(fixture, el, '#attr-11', '1', 'change');
    await submit(fixture, el);
    expect((updateVariant.mock.calls[0][1] as { attributeValues: unknown[] }).attributeValues).toEqual([
      { attributeDefinitionId: 11, optionId: 1, value: null },
      { attributeDefinitionId: 14, optionId: null, value: 'abc' },
    ]);
  });
});

describe('variant attribute edge cases', () => {
  const mk = (type: string, isRequired = false) => ({ attributeDefinitionId: 21, categoryId: 1, key: 'k', name: 'Alan', type, isRequired, etag: '"a"', options: [] });
  const withDef = (type: string) => ({
    getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f"' }),
    getCategory: vi.fn().mockResolvedValue({ value: { ...CATEGORY, attributes: [mk(type)] }, etag: '"c"' }),
  });
  async function basics(type_: string, api: Record<string, unknown> = {}) {
    configure(MANAGER, { ...withDef(type_), ...api }, { familyId: '7' });
    const ctx = await mount(VariantFormComponent);
    await type(ctx.fixture, ctx.el, '#var-sku', 'B-1');
    await type(ctx.fixture, ctx.el, '#var-unit', '2', 'change');
    await type(ctx.fixture, ctx.el, '#var-price', '10');
    return ctx;
  }

  it('sends BOOLEAN false as the string "false"', async () => {
    const createVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v"', location: null });
    const { fixture, el } = await basics('BOOLEAN', { createVariant });
    await type(fixture, el, '#attr-21', 'false', 'change');
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await submit(fixture, el);
    expect((createVariant.mock.calls[0][1] as { attributeValues: unknown[] }).attributeValues).toEqual([{ attributeDefinitionId: 21, optionId: null, value: 'false' }]);
  });

  it('rejects TEXT over 200 characters and an invalid NUMBER locally', async () => {
    const createVariant = vi.fn();
    const text200 = await basics('TEXT', { createVariant });
    await type(text200.fixture, text200.el, '#attr-21', 'x'.repeat(201));
    await submit(text200.fixture, text200.el);
    expect(text(text200.el.querySelector('#attr-21')!.parentElement!.querySelector('.field-error'))).toContain('200');
    TestBed.resetTestingModule();
    const num = await basics('NUMBER', { createVariant });
    await type(num.fixture, num.el, '#attr-21', '1e5');
    await submit(num.fixture, num.el);
    expect(text(num.el.querySelector('#attr-21')!.parentElement!.querySelector('.field-error'))).toContain('sayı');
    expect(createVariant).not.toHaveBeenCalled();
  });

  it('shows a non-indexed attributeValues error in the form alert', async () => {
    const createVariant = vi.fn().mockRejectedValue(problem(400, 'VALIDATION_FAILED', { errors: { attributeValues: ['En fazla 100 değer.'] } }));
    const { fixture, el } = await basics('TEXT', { createVariant });
    await type(fixture, el, '#attr-21', 'a');
    await submit(fixture, el);
    expect(text(el.querySelector('#form-error'))).toContain('En fazla 100 değer.');
  });

  it('keeps entered attributes when the PUT response has no attributeValues', async () => {
    const updateVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v2"' });
    const api = { ...withDef('TEXT'), updateVariant, getVariantVersioned: vi.fn().mockResolvedValue({ value: { ...variantDetail(), stock: {}, attributeValues: [] }, etag: '"v1"' }) };
    configure(MANAGER, api, { variantId: '10001' });
    const { fixture, el, cmp } = await mount(VariantFormComponent);
    await type(fixture, el, '#attr-21', 'kalsın');
    await submit(fixture, el);
    expect((el.querySelector('#attr-21') as HTMLInputElement).value).toBe('kalsın');
    expect(cmp.hasUnsaved()).toBe(false);
  });
});

describe('variant shelf and stock policy', () => {
  const stored = (over: object = {}) => ({
    ...variantDetail(), stock: {}, attributeValues: [],
    shelfAssignment: { shelfId: 1, code: 'A-1', name: 'Boya rafı', isActive: true },
    stockPolicy: { shelfMinimum: '10.000', shelfRequestQuantity: '5.000', warehouseMinimum: null, targetStock: null },
    ...over,
  });
  const edit = (api: Record<string, unknown> = {}, v: object = stored()) =>
    configure(MANAGER, { getVariantVersioned: vi.fn().mockResolvedValue({ value: v, etag: '"v1"' }), ...api }, { variantId: '10001' });
  const press = (el: HTMLElement, label: string) =>
    Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label)!.click();

  it('create: offers only active shelves and sends shelfId', async () => {
    const createVariant = vi.fn().mockResolvedValue({ value: variantDetail(), etag: '"v"', location: null });
    configure(MANAGER, { getProductFamily: vi.fn().mockResolvedValue({ value: familyDetail, etag: '"f"' }), createVariant }, { familyId: '7' });
    const { fixture, el } = await mount(VariantFormComponent);
    expect(Array.from(el.querySelectorAll('#var-shelf option')).map((o) => text(o))).toEqual(['Rafsız', 'A-1 - Boya rafı']);
    await type(fixture, el, '#var-sku', 'B-1');
    await type(fixture, el, '#var-unit', '2', 'change');
    await type(fixture, el, '#var-price', '10');
    await type(fixture, el, '#var-shelf', '1', 'change');
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await submit(fixture, el);
    expect(createVariant).toHaveBeenCalledWith(7, { sku: 'B-1', unitId: 2, salesPrice: '10.00', attributeValues: [], shelfId: 1 });
  });

  it('edit: shows history and clears the assignment with the variant ETag', async () => {
    const replace = vi.fn().mockResolvedValue({ value: stored(), etag: '"v2"' });
    const history = { items: [{ shelf: { shelfId: 1, code: 'A-1', name: 'Boya rafı', isActive: true }, assignedAt: '2026-11-01T08:00:00Z', endedAt: null }] };
    edit({ replaceVariantShelfAssignment: replace, listVariantShelfAssignments: vi.fn().mockResolvedValue(history) });
    const { fixture, el, cmp } = await mount(VariantFormComponent);
    expect(text(el.querySelector('.recent'))).toContain('A-1 - Boya rafı');
    expect((el.querySelector('#var-shelf') as HTMLSelectElement).value).toBe('1');
    await type(fixture, el, '#var-shelf', '', 'change');
    expect(cmp.hasUnsaved()).toBe(true);
    press(el, 'Rafı kaydet');
    await fixture.whenStable();
    fixture.detectChanges();
    expect(replace).toHaveBeenCalledWith(10001, { shelfId: null }, '"v1"');
    expect(cmp.hasUnsaved()).toBe(false);
  });

  it('edit: a stale shelf save offers a reload', async () => {
    edit({ replaceVariantShelfAssignment: vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION')) });
    const { fixture, el } = await mount(VariantFormComponent);
    press(el, 'Rafı kaydet');
    await fixture.whenStable();
    fixture.detectChanges();
    expect(text(el.querySelector('#shelf-h')!.closest('section'))).toContain('Güncel hali yükle');
  });

  it('policy: seeds trimmed values, treats empty as unset, sends canonical strings', async () => {
    const replace = vi.fn().mockResolvedValue({ value: stored(), etag: '"v2"' });
    edit({ replaceVariantStockPolicy: replace }, stored({ unit: { unitId: 3, code: 'KG', name: 'Kilogram', allowsFractionalQuantity: true } }));
    const { fixture, el } = await mount(VariantFormComponent);
    expect((el.querySelector('#pol-shelfMinimum') as HTMLInputElement).value).toBe('10');
    await type(fixture, el, '#pol-warehouseMinimum', '2,5');
    press(el, 'Politikayı kaydet');
    await fixture.whenStable();
    expect(replace).toHaveBeenCalledWith(10001, { shelfMinimum: '10.000', shelfRequestQuantity: '5.000', warehouseMinimum: '2.500', targetStock: null }, '"v1"');
  });

  it('policy: rejects fractions on integral units and a zero request quantity; maps server errors', async () => {
    const replace = vi.fn().mockRejectedValue(problem(400, 'VALIDATION_FAILED', { errors: { targetStock: ['Hedef minimumdan küçük olamaz.'] } }));
    edit({ replaceVariantStockPolicy: replace });
    const { fixture, el } = await mount(VariantFormComponent);
    await type(fixture, el, '#pol-warehouseMinimum', '2,5');
    await type(fixture, el, '#pol-shelfRequestQuantity', '0');
    press(el, 'Politikayı kaydet');
    await fixture.whenStable();
    fixture.detectChanges();
    expect(replace).not.toHaveBeenCalled();
    expect(text(el.querySelector('#pol-warehouseMinimum')!.parentElement)).toContain('tam sayı');
    expect(text(el.querySelector('#pol-shelfRequestQuantity')!.parentElement)).toContain('sıfırdan büyük');
    await type(fixture, el, '#pol-warehouseMinimum', '2');
    await type(fixture, el, '#pol-shelfRequestQuantity', '4');
    await type(fixture, el, '#pol-targetStock', '1');
    press(el, 'Politikayı kaydet');
    await fixture.whenStable();
    fixture.detectChanges();
    expect(text(el.querySelector('#pol-targetStock')!.parentElement)).toContain('Hedef minimumdan');
  });
});
