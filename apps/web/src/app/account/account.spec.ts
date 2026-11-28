import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { provideApiClient } from '../core/api-client.provider';
import { authGuard } from '../core/auth.guard';
import { passwordChecks } from '../core/password';
import { SessionService } from '../core/session.service';
import { ChangePasswordComponent, FLASH_CHANGED } from './change-password';

const problem = (status: number, code: string, extra: Record<string, unknown> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', ...extra } as never);
const me = (mustChangePassword: boolean) => ({ userId: 'u1', userName: 'ayse', displayName: 'Ayşe', roles: ['Shelf'], permissions: ['Stock.Read'], mustChangePassword });
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('forced password corridor (guard and session)', () => {
  function setup(api: Record<string, unknown>) {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: api }] });
    return TestBed.inject(SessionService);
  }
  const guard = (url: string) => TestBed.runInInjectionContext(() => authGuard({} as never, { url } as never));

  it('redirects every route to /hesabim/sifre with the returnUrl while mustChangePassword', async () => {
    setup({ getCurrentUser: vi.fn().mockResolvedValue(me(true)) });
    expect(String(await guard('/urunler/5'))).toBe('/hesabim/sifre?returnUrl=%2Furunler%2F5');
    expect(String(await guard('/yonetim/kullanicilar'))).toBe('/hesabim/sifre?returnUrl=%2Fyonetim%2Fkullanicilar');
  });

  it('lets the change-password page itself through, and every route once the flag is false', async () => {
    const session = setup({ getCurrentUser: vi.fn().mockResolvedValue(me(true)) });
    expect(await guard('/hesabim/sifre?returnUrl=%2Fpanel')).toBe(true);
    TestBed.resetTestingModule();
    setup({ getCurrentUser: vi.fn().mockResolvedValue(me(false)) });
    expect(await guard('/urunler')).toBe(true);
    expect(session).toBeTruthy();
  });

  it('a 403 PASSWORD_CHANGE_REQUIRED reloads me and navigates to the corridor, once', async () => {
    const getCurrentUser = vi.fn().mockResolvedValueOnce(me(false)).mockResolvedValue(me(true));
    const session = setup({ getCurrentUser });
    await session.restore();
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await session.passwordChangeRequired();
    expect(session.currentUser()?.mustChangePassword).toBe(true);
    expect(nav).toHaveBeenCalledWith(['/hesabim/sifre'], expect.anything());
  });

  it('refresh keeps the previous state when /auth/me fails', async () => {
    const session = setup({ getCurrentUser: vi.fn().mockResolvedValueOnce(me(false)).mockRejectedValue(new NetworkError()) });
    await session.restore();
    await session.refresh();
    expect(session.isAuthenticated()).toBe(true);
  });
});

describe('passwordChecks (local hints only)', () => {
  it('checks length range and the user name, case-insensitively', () => {
    expect(passwordChecks('short', 'ayse')).toEqual({ length: false, userName: true });
    expect(passwordChecks('xxAYSExxxxxx', 'ayse').userName).toBe(false);
    expect(passwordChecks('a'.repeat(129), null).length).toBe(false);
    expect(passwordChecks('a-fine-passphrase', 'ayse')).toEqual({ length: true, userName: true });
  });
});

describe('ChangePasswordComponent', () => {
  async function setup(mustChange: boolean, api: Record<string, unknown>, returnUrl: string | null = null) {
    const getCurrentUser = vi.fn().mockResolvedValue(me(false));
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: ApiClient, useValue: { getCurrentUser, logout: vi.fn().mockResolvedValue(undefined), login: vi.fn().mockResolvedValue(me(mustChange)), ...api } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(returnUrl ? { returnUrl } : {}) } } },
      ],
    });
    const session = TestBed.inject(SessionService);
    await session.login('ayse', 'x');
    const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    const fixture = TestBed.createComponent(ChangePasswordComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
    const type = async (id: string, v: string) => { const i = el.querySelector<HTMLInputElement>('#' + id)!; i.value = v; i.dispatchEvent(new Event('input')); await flush(); };
    const fill = async (cur = 'old-password', next = 'brand-new-passphrase', rep = next) => { await type('cp-current', cur); await type('cp-next', next); await type('cp-repeat', rep); };
    const submit = async () => { el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true })); await flush(); };
    return { fixture, el, nav, getCurrentUser, session, flush, type, fill, submit, api: TestBed.inject(ApiClient) as unknown as Record<string, ReturnType<typeof vi.fn>> };
  }

  it('forced: login layout, explanation, only logout offered, no shell back link', async () => {
    const t = await setup(true, { changeOwnPassword: vi.fn() });
    expect(t.el.querySelector('main.login-page')).not.toBeNull();
    expect(text(t.el.querySelector('h1'))).toBe('Yeni şifre belirleyin');
    expect(text(t.el)).toContain('Hesabınız yeni açıldı ya da şifreniz bir yönetici tarafından sıfırlandı.');
    expect(Array.from(t.el.querySelectorAll('button')).some((b) => text(b) === 'Çıkış yap')).toBe(true);
    expect(t.el.querySelector('.back-link')).toBeNull();
  });

  it('voluntary: inside the shell layout with the page title and the sessions note', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn() });
    expect(t.el.querySelector('main.login-page')).toBeNull();
    expect(text(t.el.querySelector('h1'))).toBe('Şifre değiştir');
    expect(text(t.el)).toContain('bu oturum açık kalır');
  });

  it('fields carry the specified autocomplete tokens and the toggle keeps a constant label', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn() });
    expect(t.el.querySelector('#cp-current')!.getAttribute('autocomplete')).toBe('current-password');
    expect(t.el.querySelector('#cp-next')!.getAttribute('autocomplete')).toBe('new-password');
    expect(t.el.querySelector('#cp-repeat')!.getAttribute('autocomplete')).toBe('new-password');
    const toggle = t.el.querySelector<HTMLButtonElement>('.pw-toggle')!;
    toggle.click();
    await t.flush();
    expect(toggle.getAttribute('aria-label')).toBe('Şifreyi göster');
    expect(toggle.getAttribute('aria-pressed')).toBe('true');
    expect(t.el.querySelector('#cp-current')!.getAttribute('type')).toBe('text');
  });

  it('requires all three fields and a matching repeat, without a request', async () => {
    const changeOwnPassword = vi.fn();
    const t = await setup(false, { changeOwnPassword });
    await t.submit();
    for (const m of ['Mevcut şifreyi yazın.', 'Yeni şifreyi yazın.', 'Yeni şifreyi tekrar yazın.']) expect(text(t.el)).toContain(m);
    await t.fill('old-password', 'brand-new-passphrase', 'different-one-here');
    await t.submit();
    expect(text(t.el)).toContain('Şifreler aynı değil.');
    expect(changeOwnPassword).not.toHaveBeenCalled();
  });

  it('forced success: sends only current and new, refreshes me, clears every field and goes to the validated returnUrl', async () => {
    const changeOwnPassword = vi.fn().mockResolvedValue(undefined);
    const t = await setup(true, { changeOwnPassword }, '/urunler/5');
    const log = vi.spyOn(console, 'log').mockImplementation(() => undefined);
    await t.fill();
    await t.submit();
    expect(changeOwnPassword).toHaveBeenCalledWith({ currentPassword: 'old-password', newPassword: 'brand-new-passphrase' });
    expect(t.getCurrentUser).toHaveBeenCalled();
    expect(t.nav).toHaveBeenCalledWith('/urunler/5');
    const cmp = t.fixture.componentInstance as unknown as { current(): string; next(): string; repeat(): string };
    expect([cmp.current(), cmp.next(), cmp.repeat()]).toEqual(['', '', '']);
    expect(JSON.stringify(log.mock.calls)).not.toContain('brand-new');
    expect(location.href).not.toContain('brand-new');
    log.mockRestore();
  });

  it('forced success ignores an external returnUrl and falls back to /panel', async () => {
    const t = await setup(true, { changeOwnPassword: vi.fn().mockResolvedValue(undefined) }, '//evil.example');
    await t.fill();
    await t.submit();
    expect(t.nav).toHaveBeenCalledWith('/panel');
  });

  it('voluntary success: stays, shows the flash, fields cleared', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn().mockResolvedValue(undefined) });
    await t.fill();
    await t.submit();
    expect(text(t.el)).toContain(FLASH_CHANGED);
    expect(t.nav).not.toHaveBeenCalled();
    expect(t.el.querySelector<HTMLInputElement>('#cp-next')!.value).toBe('');
  });

  it('wrong current password: message under the field, field cleared, lockout helper after the first failure', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn().mockRejectedValue(problem(400, 'VALIDATION_FAILED', { errors: { currentPassword: ['x'] } })) });
    await t.fill();
    await t.submit();
    expect(text(t.el)).toContain('Mevcut şifre yanlış ya da hesap geçici olarak kilitli.');
    expect(text(t.el)).toContain('Çok sayıda yanlış denemede hesap geçici olarak kilitlenir.');
    expect(t.el.querySelector<HTMLInputElement>('#cp-current')!.value).toBe('');
    expect(t.el.querySelector<HTMLInputElement>('#cp-next')!.value).toBe('brand-new-passphrase');
  });

  it('PASSWORD_REJECTED lists the server reasons incl. SameAsCurrent and keeps the fields', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn().mockRejectedValue(problem(400, 'PASSWORD_REJECTED', { reasons: ['SameAsCurrent', 'TooCommon'] })) });
    await t.fill();
    await t.submit();
    expect(text(t.el)).toContain('Yeni şifre mevcut şifreyle aynı olamaz.');
    expect(text(t.el)).toContain('Bu şifre çok yaygın.');
    expect(t.el.querySelector<HTMLInputElement>('#cp-next')!.value).toBe('brand-new-passphrase');
  });

  it('unknown rejection reasons fall back to the generic line', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn().mockRejectedValue(problem(400, 'PASSWORD_REJECTED', { reasons: ['Whatever'] })) });
    await t.fill();
    await t.submit();
    expect(text(t.el)).toContain('Şifre kurallara uymuyor. Daha uzun ve özgün bir şifre deneyin.');
  });

  it('STALE_VERSION asks to sign in again; 503, 500 and network use the specified wording', async () => {
    const run = async (error: unknown) => {
      TestBed.resetTestingModule();
      const t = await setup(false, { changeOwnPassword: vi.fn().mockRejectedValue(error) });
      await t.fill();
      await t.submit();
      return text(t.el);
    };
    const stale = await run(problem(409, 'STALE_VERSION'));
    expect(stale).toContain('Lütfen yeniden giriş yapın.');
    expect(stale).toContain('Girişe git');
    expect(await run(problem(503, 'SERVICE_BUSY'))).toContain('Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.');
    expect(await run(problem(500, 'X'))).toContain('Beklenmeyen bir hata oluştu.');
    const net = await run(new NetworkError());
    expect(net).toContain('Bağlantı koptu. Tekrar deneyin.');
    expect(net).not.toContain('değişip değişmediği belli değil');
  });

  it('after a network failure a later wrong-current result adds the "already changed" hint', async () => {
    const changeOwnPassword = vi.fn().mockRejectedValueOnce(new NetworkError()).mockRejectedValue(problem(400, 'VALIDATION_FAILED', { errors: { currentPassword: ['x'] } }));
    const t = await setup(false, { changeOwnPassword });
    await t.fill();
    await t.submit();
    await t.fill();
    await t.submit();
    expect(text(t.el)).toContain('Şifreniz zaten değişmiş olabilir');
  });

  it('shows the live policy status only after a blur or pause, for length and user name', async () => {
    const t = await setup(false, { changeOwnPassword: vi.fn() });
    await t.type('cp-next', 'ayse-short');
    expect(text(t.el)).not.toContain('Eksik');
    t.el.querySelector<HTMLInputElement>('#cp-next')!.dispatchEvent(new Event('blur'));
    await t.flush();
    expect(text(t.el)).toContain('Eksik');
  });
});

describe('provideApiClient 403 PASSWORD_CHANGE_REQUIRED handling', () => {
  const run = async (call: (api: ApiClient) => Promise<unknown>, response: () => Response) => {
    TestBed.resetTestingModule();
    const passwordChangeRequired = vi.fn().mockResolvedValue(undefined);
    TestBed.configureTestingModule({ providers: [provideApiClient(), { provide: SessionService, useValue: { passwordChangeRequired, expire: vi.fn() } }] });
    const spy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => response());
    await call(TestBed.inject(ApiClient)).catch(() => undefined);
    spy.mockRestore();
    return passwordChangeRequired;
  };
  const forbidden = (body: string) => () => new Response(body, { status: 403, headers: { 'Content-Type': 'application/problem+json' } });

  it('calls session.passwordChangeRequired for that code on an ordinary call', async () => {
    const fn = await run((api) => api.listUsers(), forbidden(JSON.stringify({ code: 'PASSWORD_CHANGE_REQUIRED', status: 403, title: 't' })));
    expect(fn).toHaveBeenCalledTimes(1);
  });

  it('ignores other 403 codes, /auth/password and a non-JSON 403 body', async () => {
    expect(await run((api) => api.listUsers(), forbidden(JSON.stringify({ code: 'FORBIDDEN', status: 403, title: 't' })))).not.toHaveBeenCalled();
    expect(await run((api) => api.changeOwnPassword({ currentPassword: 'a', newPassword: 'b' }), forbidden(JSON.stringify({ code: 'PASSWORD_CHANGE_REQUIRED' })))).not.toHaveBeenCalled();
    expect(await run((api) => api.logout(), forbidden(JSON.stringify({ code: 'PASSWORD_CHANGE_REQUIRED' })))).not.toHaveBeenCalled();
    expect(await run((api) => api.listUsers(), forbidden('<html>nope</html>'))).not.toHaveBeenCalled();
  });
});

describe('corridor dedupe and change-password edge cases', () => {
  it('two concurrent 403s cause one reload and one navigation', async () => {
    const getCurrentUser = vi.fn().mockResolvedValueOnce(me(false)).mockResolvedValue(me(true));
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: { getCurrentUser } }] });
    const session = TestBed.inject(SessionService);
    await session.restore();
    getCurrentUser.mockClear();
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await Promise.all([session.passwordChangeRequired(), session.passwordChangeRequired()]);
    expect(getCurrentUser).toHaveBeenCalledTimes(1);
    expect(nav).toHaveBeenCalledTimes(1);
  });

  async function cpSetup(api: Record<string, unknown>) {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: ApiClient, useValue: { getCurrentUser: vi.fn().mockRejectedValue(new NetworkError()), login: vi.fn().mockResolvedValue(me(true)), ...api } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
      ],
    });
    const session = TestBed.inject(SessionService);
    await session.login('ayse', 'x');
    const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    const fixture = TestBed.createComponent(ChangePasswordComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    for (const [id, v] of [['cp-current', 'old-password'], ['cp-next', 'brand-new-passphrase'], ['cp-repeat', 'brand-new-passphrase']]) {
      const i = el.querySelector<HTMLInputElement>('#' + id)!;
      i.value = v;
      i.dispatchEvent(new Event('input'));
    }
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await fixture.whenStable();
    fixture.detectChanges();
    return { el, session, nav };
  }

  it('forced success with a failing /auth/me re-read still clears the flag locally and leaves the corridor', async () => {
    const t = await cpSetup({ changeOwnPassword: vi.fn().mockResolvedValue(undefined) });
    expect(t.session.currentUser()?.mustChangePassword).toBe(false);
    expect(t.nav).toHaveBeenCalledWith('/panel');
  });

  it('a 401 shows a clear message', async () => {
    const t = await cpSetup({ changeOwnPassword: vi.fn().mockRejectedValue(problem(401, 'UNAUTHENTICATED')) });
    expect(text(t.el)).toContain('Oturumunuz sona erdi.');
  });
});
