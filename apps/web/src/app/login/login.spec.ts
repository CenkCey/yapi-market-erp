import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { ProductListContext } from '../products/list-query';
import { LoginComponent } from './login';

const user = { userId: '1', userName: 'ayse', displayName: 'Ayşe', roles: ['Manager'], permissions: [] };

async function setup(login: ReturnType<typeof vi.fn>, returnUrl: string | null = null, beforeCreate?: () => void) {
  TestBed.configureTestingModule({
    imports: [LoginComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { login } },
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(returnUrl === null ? {} : { returnUrl }) } } },
    ],
  });
  beforeCreate?.();
  const fixture = TestBed.createComponent(LoginComponent);
  await fixture.whenStable();
  const el = fixture.nativeElement as HTMLElement;
  const type = (id: string, value: string) => {
    const input = el.querySelector<HTMLInputElement>('#' + id)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
  };
  const submit = async () => {
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    await fixture.whenStable();
    fixture.detectChanges();
  };
  return { fixture, el, type, submit };
}

describe('LoginComponent', () => {
  it('renders the login form as a glass card with the brand panel and no theme toggle', async () => {
    const { el } = await setup(vi.fn());
    expect(el.querySelector('form.glass-card.login-card')).not.toBeNull();
    expect(el.querySelector('.login-brand')).not.toBeNull();
    expect(el.querySelector('[role="menuitemradio"]')).toBeNull();
  });

  it('puts focus on the first field when the page appears (e.g. after logout)', async () => {
    const { el, fixture } = await setup(vi.fn());
    fixture.detectChanges();
    expect(document.activeElement).toBe(el.querySelector('#userName'));
  });

  it('forgets the previous session list filters when the login screen appears', async () => {
    await setup(vi.fn(), null, () => {
      TestBed.inject(ProductListContext).params = { kategori: '3', sayfa: '2' };
    });
    expect(TestBed.inject(ProductListContext).params).toEqual({});
  });

  it('does not call the API when fields are empty and shows required errors', async () => {
    const login = vi.fn();
    const { el, submit } = await setup(login);
    await submit();
    expect(login).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Kullanıcı adı gerekli.');
    expect(el.textContent).toContain('Şifre gerekli.');
  });

  it('logs in and navigates to /panel on success', async () => {
    const login = vi.fn().mockResolvedValue(user);
    const { type, submit } = await setup(login);
    const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    type('userName', 'ayse');
    type('password', 'pw');
    await submit();
    expect(login).toHaveBeenCalledWith({ userName: 'ayse', password: 'pw' });
    expect(nav).toHaveBeenCalledWith('/panel');
  });

  it('shows the generic credentials error and clears the password', async () => {
    const login = vi.fn().mockRejectedValue(new ApiError(401, { code: 'INVALID_CREDENTIALS' } as never));
    const { el, type, submit } = await setup(login);
    type('userName', 'ayse');
    type('password', 'bad');
    await submit();
    expect(el.querySelector('[role=alert]')?.textContent).toContain('hatalı');
    expect(el.querySelector<HTMLInputElement>('#password')!.value).toBe('');
    expect(el.querySelector<HTMLButtonElement>('button[type=submit]')!.disabled).toBe(false);
  });

  it('has exactly one h1 and one main, and the right autofill attributes', async () => {
    const { el } = await setup(vi.fn());
    expect(el.querySelectorAll('h1').length).toBe(1);
    expect(el.querySelectorAll('main').length).toBe(1);
    expect(el.querySelector('h1')?.textContent).toContain('Hoş geldiniz');
    const u = el.querySelector('#userName')!;
    expect(u.getAttribute('autocomplete')).toBe('username');
    expect(u.getAttribute('autocapitalize')).toBe('none');
    expect(u.getAttribute('spellcheck')).toBe('false');
    expect(el.querySelector('#password')!.getAttribute('autocomplete')).toBe('current-password');
  });

  it('password toggle switches type and aria-pressed, keeps its name, and does not submit', async () => {
    const login = vi.fn();
    const { el, fixture } = await setup(login);
    const toggle = el.querySelector<HTMLButtonElement>('.pw-toggle')!;
    const pw = el.querySelector<HTMLInputElement>('#password')!;
    expect(toggle.type).toBe('button');
    expect(toggle.getAttribute('aria-controls')).toBe('password');
    expect(toggle.getAttribute('aria-label')).toBe('Şifreyi göster');
    expect(toggle.getAttribute('aria-pressed')).toBe('false');
    expect(pw.type).toBe('password');
    toggle.click();
    fixture.detectChanges();
    expect(pw.type).toBe('text');
    expect(toggle.getAttribute('aria-pressed')).toBe('true');
    expect(toggle.getAttribute('aria-label')).toBe('Şifreyi göster');
    toggle.click();
    fixture.detectChanges();
    expect(pw.type).toBe('password');
    expect(toggle.getAttribute('aria-pressed')).toBe('false');
    expect(login).not.toHaveBeenCalled();
    // tab order: toggle comes after the input
    expect(pw.compareDocumentPosition(toggle) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('links validation errors via aria-describedby with aria-invalid and a text cue', async () => {
    const { el, submit } = await setup(vi.fn());
    await submit();
    const u = el.querySelector('#userName')!;
    const p = el.querySelector('#password')!;
    expect(u.getAttribute('aria-invalid')).toBe('true');
    expect(u.getAttribute('aria-describedby')).toBe('userName-err');
    expect(p.getAttribute('aria-invalid')).toBe('true');
    expect(p.getAttribute('aria-describedby')).toBe('password-err');
    expect(el.querySelector('#userName-err')?.textContent).toContain('Hata:');
    expect(el.querySelector('#password-err')?.textContent).toContain('Şifre gerekli.');
  });

  it('adds login-error to both inputs on a server error, keeps user name, clears password, keeps focus', async () => {
    const login = vi.fn().mockRejectedValue(new ApiError(401, { code: 'INVALID_CREDENTIALS' } as never));
    const { el, type, submit } = await setup(login);
    type('userName', 'ayse');
    type('password', 'bad');
    el.querySelector<HTMLInputElement>('#password')!.focus();
    await submit();
    expect(el.querySelector('#login-error')?.getAttribute('role')).toBe('alert');
    expect(el.querySelector('#userName')!.getAttribute('aria-describedby')).toBe('login-error');
    expect(el.querySelector('#password')!.getAttribute('aria-describedby')).toBe('login-error');
    expect(el.querySelector<HTMLInputElement>('#userName')!.value).toBe('ayse');
    expect(el.querySelector<HTMLInputElement>('#password')!.value).toBe('');
    expect(document.activeElement).toBe(el.querySelector('#password')); // focus not moved
  });

  it('returns focus to the password field after a failed login started from the submit button', async () => {
    const login = vi.fn().mockRejectedValue(new ApiError(401, { code: 'INVALID_CREDENTIALS' } as never));
    const { el, fixture, type, submit } = await setup(login);
    type('userName', 'ayse');
    type('password', 'bad');
    const button = el.querySelector<HTMLButtonElement>('button[type=submit]')!;
    button.focus();
    expect(document.activeElement).toBe(button);
    await submit();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(document.activeElement).toBe(el.querySelector('#password'));
  });

  it('treats a whitespace-only user name as missing and does not call the API', async () => {
    const login = vi.fn();
    const { el, type, submit } = await setup(login);
    type('userName', '   ');
    type('password', 'pw');
    await submit();
    expect(login).not.toHaveBeenCalled();
    expect(el.querySelector('#userName-err')?.textContent).toContain('Kullanıcı adı gerekli.');
    expect(document.activeElement).toBe(el.querySelector('#userName'));
  });

  it('shows the loading state and prevents a double submit', async () => {
    let resolve!: (v: unknown) => void;
    const login = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const { el, fixture, type } = await setup(login);
    const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    type('userName', 'ayse');
    type('password', 'pw');
    const form = el.querySelector('form')!;
    form.dispatchEvent(new Event('submit'));
    form.dispatchEvent(new Event('submit'));
    fixture.detectChanges();
    const btn = el.querySelector<HTMLButtonElement>('button[type=submit]')!;
    expect(btn.disabled).toBe(true);
    expect(btn.textContent).toContain('Giriş yapılıyor…');
    expect(form.getAttribute('aria-busy')).toBe('true');
    const status = el.querySelector('[role=status]')!;
    expect(status.getAttribute('aria-live')).toBe('polite');
    expect(status.textContent).toContain('Giriş yapılıyor, lütfen bekleyin.');
    expect(login).toHaveBeenCalledTimes(1);
    resolve(user);
    await vi.waitFor(() => expect(nav).toHaveBeenCalledTimes(1));
    await fixture.whenStable();
    expect(nav).toHaveBeenCalledTimes(1);
  });

  it('submits via the native submit button (Enter equivalent)', async () => {
    const login = vi.fn().mockResolvedValue(user);
    const { el, type, fixture } = await setup(login);
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    type('userName', 'ayse');
    type('password', 'pw');
    el.querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    await fixture.whenStable();
    expect(login).toHaveBeenCalledTimes(1);
  });

  it('empty submit focuses the user name; filled user name with empty password focuses the password', async () => {
    const { el, type, submit } = await setup(vi.fn());
    el.querySelector<HTMLInputElement>('#password')!.focus();
    await submit();
    expect(document.activeElement).toBe(el.querySelector('#userName'));
    type('userName', 'ayse');
    await submit();
    expect(document.activeElement).toBe(el.querySelector('#password'));
  });

  it('submits when the form is submitted from inside an input (Enter path via requestSubmit)', async () => {
    // jsdom does not implement implicit submission on keydown Enter; requestSubmit fires the same submit event.
    const login = vi.fn().mockResolvedValue(user);
    const { el, type, fixture } = await setup(login);
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    type('userName', 'ayse');
    type('password', 'pw');
    el.querySelector<HTMLInputElement>('#password')!.focus();
    el.querySelector('form')!.requestSubmit();
    await fixture.whenStable();
    expect(login).toHaveBeenCalledTimes(1);
  });

  it('lists both the field error id and login-error in aria-describedby when both exist', async () => {
    const login = vi.fn().mockRejectedValue(
      new ApiError(400, { code: 'VALIDATION_FAILED', errors: { UserName: ['Geçersiz ad.'] } } as never),
    );
    const { el, type, submit } = await setup(login);
    type('userName', 'a');
    type('password', 'b');
    await submit();
    expect(el.querySelector('#userName-err')?.textContent).toContain('Geçersiz ad.');
    expect(el.querySelector('#login-error')).toBeTruthy();
    expect(el.querySelector('#userName')!.getAttribute('aria-describedby')).toBe('userName-err login-error');
  });

  it('after a failed login aria-busy is false and the status text is cleared', async () => {
    const login = vi.fn().mockRejectedValue(new ApiError(401, { code: 'INVALID_CREDENTIALS' } as never));
    const { el, type, submit } = await setup(login);
    type('userName', 'ayse');
    type('password', 'bad');
    await submit();
    expect(el.querySelector('form')!.getAttribute('aria-busy')).toBe('false');
    expect(el.querySelector('[role=status]')!.textContent!.trim()).toBe('');
    // live region is outside the busy form
    expect(el.querySelector('form')!.contains(el.querySelector('[role=status]'))).toBe(false);
  });

  it('clears the stale server error and login-error references when the user edits a field', async () => {
    const login = vi.fn().mockRejectedValue(new ApiError(401, { code: 'INVALID_CREDENTIALS' } as never));
    const { el, type, submit, fixture } = await setup(login);
    type('userName', 'ayse');
    type('password', 'bad');
    await submit();
    expect(el.querySelector('#login-error')).toBeTruthy();
    type('password', 'x');
    fixture.detectChanges();
    expect(el.querySelector('#login-error')).toBeNull();
    expect(el.querySelector('#userName')!.getAttribute('aria-describedby')).toBeNull();
    expect(el.querySelector('#password')!.getAttribute('aria-describedby')).toBeNull();
  });

  it('has name attributes and the busy button carries the is-busy class only while submitting', async () => {
    let resolve!: (v: unknown) => void;
    const login = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const { el, fixture, type } = await setup(login);
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    expect(el.querySelector('#userName')!.getAttribute('name')).toBe('username');
    expect(el.querySelector('#password')!.getAttribute('name')).toBe('password');
    const btn = el.querySelector<HTMLButtonElement>('button[type=submit]')!;
    expect(btn.classList.contains('is-busy')).toBe(false);
    type('userName', 'ayse');
    type('password', 'pw');
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    fixture.detectChanges();
    expect(btn.classList.contains('is-busy')).toBe(true);
    resolve(user);
    await fixture.whenStable();
  });

  it('trims the user name before calling the API but not the password', async () => {
    const login = vi.fn().mockResolvedValue(user);
    const { type, submit } = await setup(login);
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    type('userName', '  ayse  ');
    type('password', ' pw ');
    await submit();
    expect(login).toHaveBeenCalledWith({ userName: 'ayse', password: ' pw ' });
  });

  it.each([
    ['//evil.example', '/panel'],
    ['https://evil.example', '/panel'],
    ['/giris', '/panel'],
    ['/urunler/5', '/urunler/5'],
  ])('returnUrl %s navigates to %s', async (returnUrl, expected) => {
    const login = vi.fn().mockResolvedValue(user);
    const { type, submit } = await setup(login, returnUrl);
    const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    type('userName', 'ayse');
    type('password', 'pw');
    await submit();
    expect(nav).toHaveBeenCalledWith(expected);
  });

  it('shows Retry-After on rate limiting', async () => {
    const login = vi.fn().mockRejectedValue(new ApiError(429, { code: 'RATE_LIMITED' } as never, 45));
    const { el, type, submit } = await setup(login);
    type('userName', 'a');
    type('password', 'b');
    await submit();
    expect(el.querySelector('[role=alert]')?.textContent).toContain('45 saniye');
  });
});
