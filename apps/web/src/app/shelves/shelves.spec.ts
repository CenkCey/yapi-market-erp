import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { ShelfListComponent } from './shelf-list';

const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const shelf = (id: number, code: string, isActive = true) => ({ shelfId: id, code, name: 'Raf ' + code, isActive, etag: `"s${id}"` });
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

async function setup(permissions: string[], api: Record<string, unknown> = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listShelves: vi.fn().mockResolvedValue({ items: [shelf(1, 'A-1'), shelf(2, 'B-2', false)], totalCount: 2, page: 1, pageSize: 100 }), ...api } },
      { provide: SessionService, useValue: { currentUser: signal({ permissions }) } },
    ],
  });
  const fixture = TestBed.createComponent(ShelfListComponent);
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
  const submit = async (form: HTMLFormElement) => { form.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
  return { el, cmp: fixture.componentInstance, click, type, submit, flush };
}

describe('ShelfListComponent', () => {
  it('lists shelves with status; no write controls without Catalog.Manage', async () => {
    const { el } = await setup(['Catalog.Read']);
    expect(Array.from(el.querySelectorAll('tbody tr')).map((r) => text(r.querySelector('.badge')))).toEqual(['Aktif', 'Pasif']);
    expect(el.querySelector('form')).toBeNull();
    expect(el.querySelector('tbody button')).toBeNull();
  });

  it('create: validates locally, shows DUPLICATE_VALUE, then adds the shelf', async () => {
    const createShelf = vi.fn().mockRejectedValueOnce(problem(409, 'DUPLICATE_VALUE')).mockResolvedValue({ value: shelf(3, 'C-3'), etag: '"s3"' });
    const { el, cmp, type, submit, click } = await setup(['Catalog.Manage'], { createShelf });
    await click('Yeni raf');
    await submit(el.querySelector('form')!);
    expect(el.querySelectorAll('.field-error')).toHaveLength(2);
    await type('#shelf-code', 'C-3');
    await type('#shelf-name', 'Yeni');
    expect(cmp.hasUnsaved()).toBe(true);
    await submit(el.querySelector('form')!);
    expect(text(el.querySelector('form .alert'))).toContain('zaten kayıtlı');
    await submit(el.querySelector('form')!);
    expect(createShelf).toHaveBeenLastCalledWith({ code: 'C-3', name: 'Yeni' });
    expect(el.querySelectorAll('tbody tr')).toHaveLength(3);
    expect(cmp.hasUnsaved()).toBe(false);
  });

  it('edit sends If-Match; STALE_VERSION offers a reload', async () => {
    const updateShelf = vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockResolvedValue({ value: { ...shelf(1, 'A-9'), etag: '"s1b"' }, etag: '"s1b"' });
    const { el, click, type, submit } = await setup(['Catalog.Manage'], { updateShelf });
    await click('Düzenle');
    await type('#shelf-code', 'A-9');
    await submit(el.querySelector('form')!);
    expect(updateShelf).toHaveBeenCalledWith(1, { code: 'A-9', name: 'Raf A-1' }, '"s1"');
    expect(text(el.querySelector('form .alert'))).toContain('Güncel hali yükle');
    await submit(el.querySelector('form')!);
    expect(text(el.querySelector('tbody tr'))).toContain('A-9');
  });

  it('deactivate: dialog Vazgeç does nothing; IN_USE explains; success marks Pasif', async () => {
    const deactivateShelf = vi.fn().mockRejectedValueOnce(problem(409, 'IN_USE')).mockResolvedValue({ value: shelf(1, 'A-1', false), etag: '"s1c"' });
    const { el, click, flush } = await setup(['Catalog.Manage'], { deactivateShelf });
    const inDialog = async (label: string) => {
      Array.from(el.querySelectorAll<HTMLButtonElement>('.modal button')).find((b) => text(b) === label)!.click();
      await flush();
    };
    const confirmSpy = vi.spyOn(window, 'confirm');
    await click('Pasife al');
    expect(text(el.querySelector('.modal h2'))).toBe('Raf pasife alınsın mı?');
    await inDialog('Vazgeç');
    expect(el.querySelector('.modal')).toBeNull();
    expect(deactivateShelf).not.toHaveBeenCalled();
    await click('Pasife al');
    await inDialog('Pasife al');
    expect(deactivateShelf).toHaveBeenCalledWith(1, '"s1"');
    expect(text(el.querySelector('.modal .alert'))).toContain('aktif varyant');
    await inDialog('Pasife al');
    expect(el.querySelector('.modal')).toBeNull();
    expect(text(el.querySelector('tbody tr .badge'))).toBe('Pasif');
    expect(confirmSpy).not.toHaveBeenCalled();
  });
});
