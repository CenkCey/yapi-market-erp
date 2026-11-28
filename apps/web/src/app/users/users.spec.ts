import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { of } from 'rxjs';
import { passwordRejectionTexts, safeReturnUrl } from '../core/password';
import { sortRoles } from '../core/roles';
import { SessionService } from '../core/session.service';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { RolePickerComponent } from './role-picker';
import { SORT_PARAMS, USER_ID_RE, describeUserFailure, sameSet } from './user-common';
import { UserCreateDialogComponent } from './user-create-dialog';
import { UserDetailComponent } from './user-detail';
import { UserListComponent } from './user-list';

const ID = '7c2d0000-0000-4000-8000-00000000e113';
const ME = '11111111-1111-4111-8111-111111111111';
const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const user = (over: Record<string, unknown> = {}) => ({
  userId: ID, userName: 'ayse', displayName: 'Ayşe Kaya', roles: ['Shelf'], isActive: true, mustChangePassword: false,
  createdAt: '2026-11-01T08:00:00Z', deactivatedAt: null, etag: '"u1"', ...over,
});
const versioned = (value: unknown, etag = '"u2"') => ({ value, etag });
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('user helpers', () => {
  it('maps every PASSWORD_REJECTED reason, collapsing unknown or empty to the generic line', () => {
    const t = (reasons: unknown) => passwordRejectionTexts(problem(400, 'PASSWORD_REJECTED', { reasons }));
    expect(t(['TooShort'])).toEqual(['En az 10 karakter olmalı.']);
    expect(t(['TooLong'])).toEqual(['En fazla 128 karakter olabilir.']);
    expect(t(['TooCommon'])[0]).toContain('çok yaygın');
    expect(t(['ContainsUserName'])).toEqual(['Şifre kullanıcı adını içermemeli.']);
    expect(t(['SameAsCurrent'])).toEqual(['Yeni şifre mevcut şifreyle aynı olamaz.']);
    expect(t(['TooShort', 'TooCommon'])).toHaveLength(2);
    expect(t(['Brand-new'])[0]).toContain('Şifre kurallara uymuyor');
    expect(t([])[0]).toContain('Şifre kurallara uymuyor');
    expect(t(['TooShort', 'Brand-new'])).toEqual(['En az 10 karakter olmalı.']);
  });

  it('maps the W16 6.5 error table', () => {
    const k = (e: unknown) => describeUserFailure(e).kind;
    expect(k(problem(409, 'STALE_VERSION'))).toBe('stale');
    expect(k(problem(428, 'PRECONDITION_REQUIRED'))).toBe('stale');
    expect(k(problem(409, 'LAST_MANAGER'))).toBe('lastManager');
    expect(describeUserFailure(problem(409, 'LAST_MANAGER')).message).toContain("son etkin Yönetici'yi");
    expect(k(problem(409, 'SELF_LOCKOUT'))).toBe('selfLockout');
    expect(k(problem(409, 'INVALID_STATE_TRANSITION'))).toBe('invalidState');
    expect(k(problem(409, 'DUPLICATE_VALUE'))).toBe('duplicate');
    expect(k(problem(400, 'PASSWORD_REJECTED'))).toBe('passwordRejected');
    expect(k(problem(400, 'VALIDATION_FAILED'))).toBe('validation');
    expect(k(problem(403, 'PASSWORD_CHANGE_REQUIRED'))).toBe('passwordChangeRequired');
    expect(k(problem(403, 'FORBIDDEN'))).toBe('forbidden');
    expect(k(problem(404, 'NOT_FOUND'))).toBe('notFound');
    expect(k(problem(503, 'SERVICE_BUSY'))).toBe('busy');
    expect(describeUserFailure(problem(503, 'SERVICE_BUSY')).message).toBe('Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.');
    expect(k(problem(500, 'X'))).toBe('other');
    expect(describeUserFailure(new NetworkError(), 'create').message).toContain('oluşturulup oluşturulmadığı belli değil');
    expect(describeUserFailure(new NetworkError(), 'repeatable').message).toContain('Tekrar denemek güvenlidir.');
  });

  it('sorts roles in ADR-026 order and keeps unknown roles last', () => {
    expect(sortRoles(['Sales', 'Zeta', 'Manager', 'Shelf'])).toEqual(['Manager', 'Shelf', 'Sales', 'Zeta']);
    expect(sameSet(['A', 'B'], ['B', 'A'])).toBe(true);
    expect(sameSet(['A'], ['A', 'B'])).toBe(false);
  });

  it('safeReturnUrl accepts only internal paths and never the corridor itself', () => {
    expect(safeReturnUrl('/urunler/5')).toBe('/urunler/5');
    expect(safeReturnUrl('//evil.example')).toBeNull();
    expect(safeReturnUrl('https://evil.example')).toBeNull();
    expect(safeReturnUrl('/hesabim/sifre')).toBeNull();
    expect(safeReturnUrl(null)).toBeNull();
  });

  it('sort tokens map to contract values (whitelist) and UUIDs are checked locally', () => {
    expect(SORT_PARAMS['yeni']).toBe('-createdAt');
    expect(SORT_PARAMS['-yeni']).toBe('createdAt');
    expect(SORT_PARAMS['bogus']).toBeUndefined();
    expect(USER_ID_RE.test(ID)).toBe(true);
    expect(USER_ID_RE.test('abc')).toBe(false);
  });

  it('nav shows Yönetim > Kullanıcılar only with Users.Manage; audit entry waits for its route', () => {
    const users = (perms: string[], routes = ['/yonetim/kullanicilar']) =>
      visibleNavGroups(NAV_GROUPS, perms, (p) => routes.includes(p)).filter((g) => g.label === 'Yönetim').flatMap((g) => g.items.map((i) => i.path));
    expect(users(['Users.Manage'])).toEqual(['/yonetim/kullanicilar']);
    expect(users([])).toEqual([]);
    expect(users(['Audit.View'])).toEqual([]);
    expect(users(['Audit.View', 'Users.Manage'], ['/yonetim/kullanicilar', '/yonetim/denetim'])).toHaveLength(2);
  });
});

describe('RolePickerComponent', () => {
  it('keeps unknown roles when toggling and shows them read-only; counts selections', async () => {
    TestBed.configureTestingModule({});
    const fixture = TestBed.createComponent(RolePickerComponent);
    fixture.componentRef.setInput('roles', ['Shelf', 'Future']);
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el)).toContain('2 rol seçili');
    expect(text(el)).toContain('Future');
    const sales = el.querySelector<HTMLInputElement>('#rp-Sales')!;
    sales.checked = true;
    sales.dispatchEvent(new Event('change'));
    expect(fixture.componentInstance.roles()).toEqual(['Shelf', 'Sales', 'Future']);
    const shelf = el.querySelector<HTMLInputElement>('#rp-Shelf')!;
    shelf.checked = false;
    shelf.dispatchEvent(new Event('change'));
    expect(fixture.componentInstance.roles()).toEqual(['Sales', 'Future']);
  });

  it('a locked row is checked, disabled and explained', async () => {
    const fixture = TestBed.createComponent(RolePickerComponent);
    fixture.componentRef.setInput('roles', ['Manager']);
    fixture.componentRef.setInput('locked', { Manager: 'Kendi Yönetici rolünüzü kaldıramazsınız.' });
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const box = el.querySelector<HTMLInputElement>('#rp-Manager')!;
    expect(box.disabled).toBe(true);
    expect(box.checked).toBe(true);
    expect(text(el)).toContain('Kendi Yönetici rolünüzü kaldıramazsınız.');
  });
});

function session(permissions: string[], userId = ME) {
  return { provide: SessionService, useValue: { currentUser: signal({ userId, userName: 'mgr', permissions }) } };
}

async function setupDetail(api: Record<string, unknown>, opts: { permissions?: string[]; userId?: string; meId?: string } = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      session(opts.permissions ?? ['Users.Manage'], opts.meId ?? ME),
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ userId: opts.userId ?? ID })) } },
    ],
  });
  const fixture = TestBed.createComponent(UserDetailComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const buttons = () => Array.from(el.querySelectorAll<HTMLButtonElement>('button'));
  const click = async (label: string) => { buttons().find((b) => text(b) === label)!.click(); await flush(); };
  const has = (label: string) => buttons().some((b) => text(b) === label) || Array.from(el.querySelectorAll('a')).some((a) => text(a) === label);
  const typeName = async (v: string) => { const i = el.querySelector<HTMLInputElement>('#ud-name')!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
  const check = async (id: string, on: boolean) => { const i = el.querySelector<HTMLInputElement>('#' + id)!; i.checked = on; i.dispatchEvent(new Event('change')); await flush(); };
  return { fixture, cmp: fixture.componentInstance, el, flush, click, has, typeName, check };
}

describe('UserDetailComponent', () => {
  const base = () => ({ getUser: vi.fn().mockResolvedValue(versioned(user(), '"u1"')) });

  it('non-UUID id shows not found without an API call; missing permission shows forbidden without a call', async () => {
    const api = base();
    const bad = await setupDetail(api, { userId: 'not-a-uuid' });
    expect(text(bad.el)).toContain('Kullanıcı bulunamadı.');
    expect(api.getUser).not.toHaveBeenCalled();
    TestBed.resetTestingModule();
    const api2 = base();
    const denied = await setupDetail(api2, { permissions: ['Catalog.Read'] });
    expect(text(denied.el)).toContain('Bu sayfayı görüntüleme yetkiniz yok.');
    expect(api2.getUser).not.toHaveBeenCalled();
  });

  it('other user: shows all actions and the Audit card stays hidden while the route does not exist', async () => {
    const t = await setupDetail(base());
    for (const l of ['Kaydet', 'Pasife al', 'Şifreyi sıfırla', 'Oturumları sonlandır']) expect(t.has(l)).toBe(true);
    expect(text(t.el)).not.toContain('Kayıtlar');
  });

  it('own account: no deactivate, no reset, no revoke, Yönetici locked, link to change password', async () => {
    const api = { getUser: vi.fn().mockResolvedValue(versioned(user({ userId: ME, roles: ['Manager'] }), '"u1"')) };
    const t = await setupDetail(api, { userId: ME });
    for (const l of ['Pasife al', 'Şifreyi sıfırla', 'Oturumları sonlandır']) expect(t.has(l)).toBe(false);
    expect(t.has('Şifremi değiştir')).toBe(true);
    expect(text(t.el)).toContain('Kendi hesabınızı pasife alamazsınız.');
    expect(text(t.el)).toContain('Kendi oturumlarınızı bu ekrandan sonlandıramazsınız.');
    expect(t.el.querySelector<HTMLInputElement>('#ud-roles-Manager')!.disabled).toBe(true);
    expect(t.el.querySelector<HTMLInputElement>('#ud-roles-Shelf')!.disabled).toBe(false);
  });

  it('saves the name with If-Match, takes the new ETag and the new base', async () => {
    const api = { ...base(), updateUser: vi.fn().mockResolvedValue(versioned(user({ displayName: 'Ayşe K.' }), '"u2"')) };
    const t = await setupDetail(api);
    const save = () => Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Kaydet')!;
    expect(save().disabled).toBe(true);
    await t.typeName('  Ayşe K.  ');
    expect(save().disabled).toBe(false);
    await t.click('Kaydet');
    expect(api.updateUser).toHaveBeenCalledWith(ID, { displayName: 'Ayşe K.' }, '"u1"');
    expect(text(t.el)).toContain('Görünen ad kaydedildi.');
    expect(text(t.el.querySelector('h1'))).toBe('Ayşe K.');
    expect(t.cmp.hasUnsaved()).toBe(false);
  });

  it('role card: zero roles disables save with an inline message; saving sends the roles with the ETag', async () => {
    const api = { ...base(), replaceUserRoles: vi.fn().mockResolvedValue(versioned(user({ roles: ['Shelf', 'Sales'] }))) };
    const t = await setupDetail(api);
    const save = () => Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Rolleri kaydet')!;
    await t.check('ud-roles-Shelf', false);
    expect(text(t.el)).toContain('En az bir rol seçin.');
    expect(save().disabled).toBe(true);
    await t.check('ud-roles-Shelf', true);
    await t.check('ud-roles-Sales', true);
    await t.click('Rolleri kaydet');
    expect(api.replaceUserRoles).toHaveBeenCalledWith(ID, { roles: ['Shelf', 'Sales'] }, '"u1"');
    expect(text(t.el)).toContain('Roller kaydedildi.');
  });

  it('LAST_MANAGER keeps the draft and explains', async () => {
    const api = { ...base(), replaceUserRoles: vi.fn().mockRejectedValue(problem(409, 'LAST_MANAGER')) };
    const t = await setupDetail(api);
    await t.check('ud-roles-Sales', true);
    await t.click('Rolleri kaydet');
    expect(text(t.el)).toContain("son etkin Yönetici'yi etkiler");
    expect(t.cmp['rolesDraft']()).toContain('Sales');
  });

  it('SELF_LOCKOUT resets Yönetici to checked on the own role card', async () => {
    const api = { getUser: vi.fn().mockResolvedValue(versioned(user({ userId: ME, roles: ['Manager'] }), '"u1"')), replaceUserRoles: vi.fn().mockRejectedValue(problem(409, 'SELF_LOCKOUT')) };
    const t = await setupDetail(api, { userId: ME });
    await t.check('ud-roles-Sales', true);
    t.cmp['rolesDraft'].set(['Sales']); // simulate a draft without Manager
    await t.flush();
    await t.click('Rolleri kaydet');
    expect(text(t.el)).toContain('Kendi hesabınızı pasife alamaz ya da kendi Yönetici rolünüzü kaldıramazsınız.');
    expect(t.cmp['rolesDraft']()).toContain('Manager');
  });

  it('STALE_VERSION: "Yazdıklarımı koru" re-GETs with a new ETag and keeps the draft; "Güncel hali yükle" drops it', async () => {
    const getUser = vi.fn().mockResolvedValueOnce(versioned(user(), '"u1"')).mockResolvedValue(versioned(user({ displayName: 'Sunucu Adı' }), '"u9"'));
    const api = { getUser, updateUser: vi.fn().mockRejectedValueOnce(problem(409, 'STALE_VERSION')).mockResolvedValue(versioned(user({ displayName: 'Benim' }), '"u10"')) };
    const t = await setupDetail(api);
    await t.typeName('Benim');
    await t.click('Kaydet');
    expect(text(t.el)).toContain('Bu kullanıcı siz düzenlerken değişti.');
    await t.click('Yazdıklarımı koru ve yenile');
    expect(t.cmp['nameDraft']()).toBe('Benim');
    expect(t.cmp['user']()!.displayName).toBe('Sunucu Adı');
    await t.click('Kaydet');
    expect(api.updateUser).toHaveBeenLastCalledWith(ID, { displayName: 'Benim' }, '"u9"');
    // second path
    TestBed.resetTestingModule();
    const getUser2 = vi.fn().mockResolvedValueOnce(versioned(user(), '"u1"')).mockResolvedValue(versioned(user({ displayName: 'Sunucu Adı' }), '"u9"'));
    const t2 = await setupDetail({ getUser: getUser2, updateUser: vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION')) });
    await t2.typeName('Benim');
    await t2.click('Kaydet');
    await t2.click('Güncel hali yükle');
    expect(t2.cmp['nameDraft']()).toBe('Sunucu Adı');
  });

  it('a dirty draft of another card survives a successful write elsewhere; a clean one re-syncs', async () => {
    const api = { ...base(), replaceUserRoles: vi.fn().mockResolvedValue(versioned(user({ roles: ['Shelf', 'Sales'], displayName: 'Başka Ad' }), '"u2"')) };
    const t = await setupDetail(api);
    await t.typeName('Yazılan');
    await t.check('ud-roles-Sales', true);
    await t.click('Rolleri kaydet');
    expect(t.cmp['nameDraft']()).toBe('Yazılan');
    expect(t.cmp['user']()!.displayName).toBe('Başka Ad');
    expect(t.cmp['nameDirty']()).toBe(true);
  });

  it('deactivate is blocked while a draft is dirty; the confirm runs with the ETag and the sessions text', async () => {
    const api = { ...base(), deactivateUser: vi.fn().mockResolvedValue(versioned(user({ isActive: false, deactivatedAt: '2026-11-26T09:00:00Z' }))) };
    const t = await setupDetail(api);
    await t.typeName('x');
    const btn = () => Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Pasife al')!;
    expect(btn().disabled).toBe(true);
    expect(text(t.el)).toContain('Önce değişiklikleri kaydedin ya da atın.');
    await t.typeName('Ayşe Kaya');
    await t.click('Pasife al');
    expect(text(t.el)).toContain('Ayşe Kaya pasife alınsın mı?');
    (t.el.querySelector('.modal .btn-danger') as HTMLButtonElement).click();
    await t.flush();
    expect(api.deactivateUser).toHaveBeenCalledWith(ID, '"u1"');
    expect(t.has('Yeniden etkinleştir')).toBe(true);
  });

  it('deactivate STALE_VERSION reloads, closes and warns on the page', async () => {
    const getUser = vi.fn().mockResolvedValue(versioned(user(), '"u1"'));
    const api = { getUser, deactivateUser: vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION')) };
    const t = await setupDetail(api);
    await t.click('Pasife al');
    (t.el.querySelector('.modal .btn-danger') as HTMLButtonElement).click();
    await t.flush();
    expect(t.el.querySelector('.modal')).toBeNull();
    expect(text(t.el)).toContain('Kullanıcı siz işlem yaparken değişti.');
    expect(getUser).toHaveBeenCalledTimes(2);
  });

  it('INVALID_STATE_TRANSITION shows an info line and loads the fresh user', async () => {
    const getUser = vi.fn().mockResolvedValueOnce(versioned(user({ isActive: false }), '"u1"')).mockResolvedValue(versioned(user({ isActive: true }), '"u2"'));
    const api = { getUser, reactivateUser: vi.fn().mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION')) };
    const t = await setupDetail(api);
    await t.click('Yeniden etkinleştir');
    expect(text(t.el)).toContain('Kullanıcı zaten etkin.');
    expect(t.has('Pasife al')).toBe(true);
  });

  it('403 FORBIDDEN on a write hides every action button', async () => {
    const api = { ...base(), replaceUserRoles: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) };
    const t = await setupDetail(api);
    await t.check('ud-roles-Sales', true);
    await t.click('Rolleri kaydet');
    expect(text(t.el)).toContain('Bu işlem için yetkiniz yok.');
    expect(t.has('Pasife al')).toBe(false);
    expect(t.has('Şifreyi sıfırla')).toBe(false);
  });

  it('revoke re-GETs after the 204 and flashes; reset sends the password once and never keeps it', async () => {
    const getUser = vi.fn().mockResolvedValue(versioned(user(), '"u1"'));
    const api = {
      getUser,
      revokeUserSessions: vi.fn().mockResolvedValue(undefined),
      resetUserPassword: vi.fn().mockResolvedValue(versioned(user({ mustChangePassword: true }), '"u3"')),
    };
    const log = vi.spyOn(console, 'log').mockImplementation(() => undefined);
    const t = await setupDetail(api);
    await t.click('Oturumları sonlandır');
    (t.el.querySelector('.modal .btn-danger') as HTMLButtonElement).click();
    await t.flush();
    expect(api.revokeUserSessions).toHaveBeenCalledWith(ID);
    expect(getUser).toHaveBeenCalledTimes(2);
    expect(text(t.el)).toContain('Ayşe Kaya oturumları sonlandırıldı.');

    await t.click('Şifreyi sıfırla');
    const input = t.el.querySelector<HTMLInputElement>('#ur-password')!;
    expect(input.getAttribute('autocomplete')).toBe('new-password');
    input.value = 'Gizli-Parola-12345';
    input.dispatchEvent(new Event('input'));
    await t.flush();
    (t.el.querySelector('.modal button.btn-danger') as HTMLButtonElement).click();
    await t.flush();
    expect(api.resetUserPassword).toHaveBeenCalledWith(ID, 'Gizli-Parola-12345');
    expect(t.el.querySelector('#ur-password')).toBeNull();
    expect(text(t.el)).toContain('Şifre sıfırlandı.');
    expect(text(t.el)).toContain('Şifre değişimi bekliyor');
    // password never leaks into the page, URL or console
    expect(t.el.innerHTML).not.toContain('Gizli-Parola-12345');
    expect(location.href).not.toContain('Gizli');
    expect(JSON.stringify(log.mock.calls)).not.toContain('Gizli');
    log.mockRestore();
  });

  it('reset PASSWORD_REJECTED lists server reasons and keeps the typed value; close clears it', async () => {
    const api = { ...base(), resetUserPassword: vi.fn().mockRejectedValue(problem(400, 'PASSWORD_REJECTED', { reasons: ['TooShort', 'TooCommon'] })) };
    const t = await setupDetail(api);
    await t.click('Şifreyi sıfırla');
    const input = t.el.querySelector<HTMLInputElement>('#ur-password')!;
    input.value = 'abc';
    input.dispatchEvent(new Event('input'));
    await t.flush();
    (t.el.querySelector('.modal button.btn-danger') as HTMLButtonElement).click();
    await t.flush();
    expect(text(t.el)).toContain('En az 10 karakter olmalı.');
    expect(text(t.el)).toContain('Bu şifre çok yaygın.');
    expect(t.el.querySelector<HTMLInputElement>('#ur-password')!.value).toBe('abc');
    expect(t.el.querySelector('#ur-password')!.getAttribute('aria-invalid')).toBe('true');
  });
});

async function setupList(permissions: string[], api: Record<string, unknown> = {}, query: Record<string, string> = {}) {
  const queryParamMap = of(convertToParamMap(query));
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listUsers: vi.fn().mockResolvedValue({ items: [user(), user({ userId: ME, userName: 'mgr', displayName: 'Müdür', roles: ['Manager'], isActive: false, mustChangePassword: true })], totalCount: 2, page: 1, pageSize: 25 }), ...api } },
      session(permissions),
      { provide: ActivatedRoute, useValue: { queryParamMap, snapshot: { queryParamMap: convertToParamMap(query) } } },
    ],
  });
  const fixture = TestBed.createComponent(UserListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  return { el: fixture.nativeElement as HTMLElement, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>> };
}

describe('UserListComponent', () => {
  it('without Users.Manage shows the forbidden state and makes no API call', async () => {
    const { el, api } = await setupList(['Catalog.Read']);
    expect(text(el)).toContain('Bu sayfayı görüntüleme yetkiniz yok.');
    expect(el.textContent).not.toContain('Yeni kullanıcı');
    expect(api['listUsers']).not.toHaveBeenCalled();
  });

  it('default Durum is Aktif (isActive=true, userName sort, 25 per page) and rows show status, roles and own marker', async () => {
    const { el, api } = await setupList(['Users.Manage']);
    expect(api['listUsers']).toHaveBeenCalledWith({ page: 1, pageSize: 25, sort: 'userName', isActive: true });
    const rows = el.querySelectorAll('tbody tr');
    expect(rows).toHaveLength(2);
    expect(text(rows[0])).toContain('Reyon');
    expect(text(rows[1])).toContain('Siz');
    expect(text(rows[1])).toContain('Pasif');
    expect(text(rows[1])).toContain('Şifre değişimi bekliyor');
    expect(el.querySelector('table caption')?.textContent).toContain('Kullanıcı listesi');
  });

  it('URL filters map to the contract; invalid values are dropped with a notice', async () => {
    const { el, api } = await setupList(['Users.Manage'], {}, { durum: 'tumu', rol: 'Warehouse', sirala: 'yeni', ara: ' ay ', sayfa: '2' });
    expect(api['listUsers']).toHaveBeenCalledWith({ page: 2, pageSize: 25, sort: '-createdAt', role: 'Warehouse', q: 'ay' });
    TestBed.resetTestingModule();
    const bad = await setupList(['Users.Manage'], {}, { durum: 'x', rol: 'Root', sirala: 'zzz', sayfa: '-3' });
    expect(text(bad.el)).toContain('Geçersiz filtre kaldırıldı.');
    expect(bad.api['listUsers']).toHaveBeenCalledWith({ page: 1, pageSize: 25, sort: 'userName', isActive: true });
    expect(el).toBeTruthy();
  });

  it('403 from the API shows the forbidden text without a retry button', async () => {
    const { el } = await setupList(['Users.Manage'], { listUsers: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    expect(text(el)).toContain('Bu sayfayı görüntüleme yetkiniz yok.');
    expect(text(el)).not.toContain('Tekrar dene');
  });

  it('a failed load offers Tekrar dene', async () => {
    const { el } = await setupList(['Users.Manage'], { listUsers: vi.fn().mockRejectedValue(problem(500, 'X')) });
    expect(text(el)).toContain('Kullanıcılar yüklenemedi.');
    expect(text(el)).toContain('Tekrar dene');
  });

  it('?yeni=1 opens the create dialog only with Users.Manage', async () => {
    const { el } = await setupList(['Users.Manage'], {}, { yeni: '1' });
    expect(el.querySelector('app-user-create-dialog')).not.toBeNull();
    TestBed.resetTestingModule();
    const denied = await setupList(['Catalog.Read'], {}, { yeni: '1' });
    expect(denied.el.querySelector('app-user-create-dialog')).toBeNull();
  });
});

describe('UserCreateDialogComponent', () => {
  async function setup(api: Record<string, unknown> = {}) {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: api }] });
    const fixture = TestBed.createComponent(UserCreateDialogComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
    const type = async (sel: string, v: string) => { const i = el.querySelector<HTMLInputElement>(sel)!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
    const fillAll = async () => {
      await type('#uc-userName', 'Ayse.Kaya');
      await type('#uc-displayName', 'Ayşe Kaya');
      const box = el.querySelector<HTMLInputElement>('#uc-roles-Shelf')!;
      box.checked = true;
      box.dispatchEvent(new Event('change'));
      await type('#uc-password', 'Gizli-Parola-12345');
    };
    const submit = async () => { el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
    return { fixture, el, flush, type, fillAll, submit };
  }

  it('prechecks required fields and the user name pattern locally, without a request', async () => {
    const createUser = vi.fn();
    const t = await setup({ createUser });
    await t.submit();
    const body = text(t.el);
    for (const m of ['Kullanıcı adını yazın.', 'Görünen adı yazın.', 'En az bir rol seçin.', 'İlk şifreyi yazın.']) expect(body).toContain(m);
    await t.type('#uc-userName', 'ayşe kaya');
    await t.submit();
    expect(text(t.el)).toContain('Türkçe karakter ve boşluk olmaz.');
    expect(createUser).not.toHaveBeenCalled();
  });

  it('shows the lower-case preview, sends the request once and clears the password on success', async () => {
    const createUser = vi.fn().mockResolvedValue(versioned(user()));
    const t = await setup({ createUser });
    await t.fillAll();
    expect(text(t.el)).toContain('Kaydedilecek ad: ayse.kaya');
    let created: unknown;
    t.fixture.componentInstance.created.subscribe((u) => (created = u));
    await t.submit();
    expect(createUser).toHaveBeenCalledWith({ userName: 'Ayse.Kaya', displayName: 'Ayşe Kaya', roles: ['Shelf'], initialPassword: 'Gizli-Parola-12345' });
    expect(created).toBeTruthy();
    expect((t.fixture.componentInstance as unknown as { password(): string }).password()).toBe('');
  });

  it('DUPLICATE_VALUE marks the user name field; PASSWORD_REJECTED lists reasons and keeps the value', async () => {
    const createUser = vi.fn().mockRejectedValueOnce(problem(409, 'DUPLICATE_VALUE')).mockRejectedValueOnce(problem(400, 'PASSWORD_REJECTED', { reasons: ['ContainsUserName'] }));
    const t = await setup({ createUser });
    await t.fillAll();
    await t.submit();
    expect(text(t.el)).toContain('Bu kullanıcı adı zaten kullanılıyor.');
    expect(t.el.querySelector('#uc-userName')!.getAttribute('aria-invalid')).toBe('true');
    await t.submit();
    expect(text(t.el)).toContain('Şifre kullanıcı adını içermemeli.');
    expect(t.el.querySelector<HTMLInputElement>('#uc-password')!.value).toBe('Gizli-Parola-12345');
  });

  it('a network failure on create warns that the outcome is unknown and does not retry by itself', async () => {
    const createUser = vi.fn().mockRejectedValue(new NetworkError());
    const t = await setup({ createUser });
    await t.fillAll();
    await t.submit();
    expect(text(t.el)).toContain('Kullanıcının oluşturulup oluşturulmadığı belli değil');
    expect(createUser).toHaveBeenCalledTimes(1);
  });

  it('closing a dirty dialog asks first; discarding clears the password', async () => {
    const t = await setup({});
    await t.fillAll();
    const closed = vi.fn();
    t.fixture.componentInstance.closed.subscribe(closed);
    (Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Vazgeç') as HTMLButtonElement).click();
    await t.flush();
    expect(text(t.el)).toContain('Değişiklikler atılsın mı?');
    expect(closed).not.toHaveBeenCalled();
    (Array.from(t.el.querySelectorAll('button')).find((b) => text(b) === 'Değişiklikleri at') as HTMLButtonElement).click();
    expect(closed).toHaveBeenCalled();
    expect((t.fixture.componentInstance as unknown as { password(): string }).password()).toBe('');
  });
});

describe('UserDetailComponent extra error branches', () => {
  it('DUPLICATE_VALUE on a write is shown as an error in the card', async () => {
    const api = { getUser: vi.fn().mockResolvedValue(versioned(user(), '"u1"')), updateUser: vi.fn().mockRejectedValue(problem(409, 'DUPLICATE_VALUE')) };
    const t = await setupDetail(api);
    await t.typeName('Başka');
    await t.click('Kaydet');
    expect(text(t.el)).toContain('Bu kullanıcı adı zaten kullanılıyor.');
    expect(t.cmp['nameDraft']()).toBe('Başka');
  });

  it('INVALID_STATE_TRANSITION on deactivate closes the dialog, loads fresh and says already inactive', async () => {
    const getUser = vi.fn().mockResolvedValueOnce(versioned(user(), '"u1"')).mockResolvedValue(versioned(user({ isActive: false }), '"u2"'));
    const t = await setupDetail({ getUser, deactivateUser: vi.fn().mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION')) });
    await t.click('Pasife al');
    (t.el.querySelector('.modal .btn-danger') as HTMLButtonElement).click();
    await t.flush();
    expect(t.el.querySelector('.modal')).toBeNull();
    expect(text(t.el)).toContain('Kullanıcı zaten pasif.');
    expect(t.has('Yeniden etkinleştir')).toBe(true);
  });
});
