import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { ATTRIBUTE_KEY_PATTERN, CategoryDetailComponent } from './category-detail';
import { CategoryListComponent } from './category-list';

const problem = (status: number, code: string) => new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z' } as never);
const optDef = { attributeDefinitionId: 5, categoryId: 1, key: 'renk', name: 'Renk', type: 'OPTION', isRequired: false, etag: '"a1"', options: [{ optionId: 9, value: 'Beyaz', isActive: true }] };
const cat = { categoryId: 1, name: 'Boya', attributes: [optDef], etag: '"c1"' };

function setup(permissions: string[], api: Record<string, unknown>) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listCategories: vi.fn().mockResolvedValue({ items: [{ categoryId: 1, name: 'Boya' }], totalCount: 1, page: 1, pageSize: 100 }), getCategory: vi.fn().mockResolvedValue({ value: cat, etag: '"c1"' }), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ categoryId: '1' })) } },
    ],
  });
}
async function mount<T>(type: new () => T) {
  const f = TestBed.createComponent(type);
  await f.whenStable();
  f.detectChanges();
  return { f, el: f.nativeElement as HTMLElement };
}
const flush = async (f: { detectChanges(): void; whenStable(): Promise<unknown> }) => { await f.whenStable(); f.detectChanges(); };
const click = (el: HTMLElement, label: string) => [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === label)!.click();

describe('categories', () => {
  it('key pattern', () => {
    expect(ATTRIBUTE_KEY_PATTERN.test('renk_1')).toBe(true);
    expect(ATTRIBUTE_KEY_PATTERN.test('1renk')).toBe(false);
    expect(ATTRIBUTE_KEY_PATTERN.test('Renk')).toBe(false);
  });

  it('list hides create form without Catalog.Manage', async () => {
    setup(['Catalog.Read'], {});
    const { el } = await mount(CategoryListComponent);
    expect(el.textContent).toContain('Boya');
    expect(el.querySelector('form')).toBeNull();
  });

  it('list create shows duplicate conflict', async () => {
    const createCategory = vi.fn().mockRejectedValue(problem(409, 'DUPLICATE_VALUE'));
    setup(['Catalog.Manage'], { createCategory });
    const { f, el } = await mount(CategoryListComponent);
    click(el, 'Yeni kategori');
    await flush(f);
    const input = el.querySelector<HTMLInputElement>('#cat-new')!;
    input.value = 'Boya';
    input.dispatchEvent(new Event('input'));
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush(f);
    expect(createCategory).toHaveBeenCalledWith({ name: 'Boya' });
    expect(el.querySelector('[role=alert]')?.textContent).toContain('zaten kayıtlı');
  });

  it('detail is read-only without Catalog.Manage', async () => {
    setup(['Catalog.Read'], {});
    const { el } = await mount(CategoryDetailComponent);
    expect(el.textContent).toContain('renk');
    expect(el.querySelector('form')).toBeNull();
    expect(el.textContent).not.toContain('Düzenle');
  });

  it('rename sends If-Match etag; stale offers reload', async () => {
    const updateCategory = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    setup(['Catalog.Manage'], { updateCategory });
    const { f, el } = await mount(CategoryDetailComponent);
    click(el, 'Adı düzenle');
    await flush(f);
    const input = el.querySelector<HTMLInputElement>('#cd-name')!;
    input.value = 'Boyalar';
    input.dispatchEvent(new Event('input'));
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush(f);
    expect(updateCategory).toHaveBeenCalledWith(1, { name: 'Boyalar' }, '"c1"');
    expect(el.textContent).toContain('Güncel hali yükle');
  });

  it('new attribute validates key locally, then posts', async () => {
    const createAttributeDefinition = vi.fn().mockResolvedValue({ value: { ...optDef, attributeDefinitionId: 6, key: 'kod', type: 'TEXT', options: [] }, etag: '"a2"' });
    setup(['Catalog.Manage'], { createAttributeDefinition });
    const { f, el } = await mount(CategoryDetailComponent);
    click(el, 'Özellik ekle'); f.detectChanges();
    const set = (s: string, v: string) => { const i = el.querySelector<HTMLInputElement>(s)!; i.value = v; i.dispatchEvent(new Event('input')); };
    set('#at-key', 'Bad Key'); set('#at-name', 'Kod');
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush(f);
    expect(createAttributeDefinition).not.toHaveBeenCalled();
    set('#at-key', 'kod');
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush(f);
    expect(createAttributeDefinition).toHaveBeenCalledWith(1, { key: 'kod', name: 'Kod', type: 'TEXT', isRequired: false });
  });

  const setIn = (el: HTMLElement, s: string, v: string) => { const i = el.querySelector<HTMLInputElement>(s)!; i.value = v; i.dispatchEvent(new Event('input')); };

  it('attribute save keeps unsaved option edits; editor follows the saved type', async () => {
    const updateAttributeDefinition = vi.fn().mockResolvedValue({ value: { ...optDef, name: 'Renk2', etag: '"a2"' }, etag: '"a2"' });
    const replaceAttributeOptions = vi.fn().mockResolvedValue({ value: optDef, etag: '"a3"' });
    setup(['Catalog.Manage'], { updateAttributeDefinition, replaceAttributeOptions });
    const { f, el } = await mount(CategoryDetailComponent);
    click(el, 'Düzenle'); f.detectChanges();
    click(el, 'Seçenek ekle'); f.detectChanges();
    setIn(el, '#opt-1', 'Gri'); f.detectChanges();
    const sel = el.querySelector<HTMLSelectElement>('#at-type')!;
    sel.value = 'TEXT'; sel.dispatchEvent(new Event('change')); f.detectChanges();
    expect(el.querySelector('#opt-h')).not.toBeNull();
    sel.value = 'OPTION'; sel.dispatchEvent(new Event('change'));
    setIn(el, '#at-name', 'Renk2'); f.detectChanges();
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush(f);
    expect(el.querySelector<HTMLInputElement>('#opt-1')?.value).toBe('Gri');
    click(el, 'Seçenekleri kaydet');
    await flush(f);
    expect(replaceAttributeOptions).toHaveBeenCalledWith(5, expect.anything(), '"a2"');
  });

  it('dirty attribute form counts as unsaved', async () => {
    setup(['Catalog.Manage'], {});
    const { f, el } = await mount(CategoryDetailComponent);
    click(el, 'Düzenle'); f.detectChanges();
    expect(f.componentInstance.hasUnsaved()).toBe(false);
    setIn(el, '#at-name', 'Başka'); f.detectChanges();
    expect(f.componentInstance.hasUnsaved()).toBe(true);
  });

  it('shows per-row option field errors', async () => {
    const err = new ApiError(400, { code: 'VALIDATION_ERROR', status: 400, title: 't', detail: 'd', type: 'x', traceId: 'z', errors: { 'options[0].value': ['Çok uzun.'] } } as never);
    setup(['Catalog.Manage'], { replaceAttributeOptions: vi.fn().mockRejectedValue(err) });
    const { f, el } = await mount(CategoryDetailComponent);
    click(el, 'Düzenle'); f.detectChanges();
    click(el, 'Seçenek ekle'); f.detectChanges();
    setIn(el, '#opt-1', 'Gri'); f.detectChanges();
    click(el, 'Seçenekleri kaydet');
    await flush(f);
    expect(el.querySelector('#opt-err-0')?.textContent).toContain('Çok uzun.');
  });

  it('options editor sends complete list with null id for new option; IN_USE on type change shown', async () => {
    const replaceAttributeOptions = vi.fn().mockResolvedValue({ value: optDef, etag: '"a3"' });
    const updateAttributeDefinition = vi.fn().mockRejectedValue(problem(409, 'IN_USE'));
    setup(['Catalog.Manage'], { replaceAttributeOptions, updateAttributeDefinition });
    const { f, el } = await mount(CategoryDetailComponent);
    click(el, 'Düzenle'); f.detectChanges();
    click(el, 'Seçenek ekle'); f.detectChanges();
    const i = el.querySelector<HTMLInputElement>('#opt-1')!;
    i.value = 'Gri'; i.dispatchEvent(new Event('input'));
    f.detectChanges();
    click(el, 'Seçenekleri kaydet');
    await flush(f);
    expect(replaceAttributeOptions).toHaveBeenCalledWith(5, { options: [{ optionId: 9, value: 'Beyaz', isActive: true }, { optionId: null, value: 'Gri', isActive: true }] }, '"a1"');
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush(f);
    expect(el.textContent).toContain('çakışıyor');
  });
});
