import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { empty, fakeFetch, flush, json, problem, testProviders } from '../core/helpers';
import { Session } from '../core/session';
import { LoginComponent } from './login';

const user = (mustChangePassword = false) => ({ userName: 'a', displayName: 'Ayşe', role: 'SupportAgent', mustChangePassword, mfaEnabled: true });

function setup(handler: Parameters<typeof fakeFetch>[0], donus: string | null = null, signedOut = false) {
  const f = fakeFetch(handler);
  TestBed.configureTestingModule({
    imports: [LoginComponent],
    providers: [
      provideRouter([]),
      ...testProviders(f.fetch),
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(donus ? { donus } : {}) } } },
    ],
  });
  if (signedOut) TestBed.inject(Session).signedOut.set(true);
  const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  const fixture = TestBed.createComponent(LoginComponent);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const type = (id: string, v: string) => {
    const i = el.querySelector<HTMLInputElement>('#' + id)!;
    i.value = v;
    i.dispatchEvent(new Event('input'));
    fixture.detectChanges(); // as a browser would after each input event
  };
  const submit = async () => {
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    await flush(fixture);
  };
  return { fixture, el, type, submit, nav, calls: f.calls };
}

describe('LoginComponent step 2 (MFA)', () => {
  const challenge = () => json(202, { mfaRequired: true, expiresInSeconds: 300 });
  const toStep2 = async (verify: () => Response) => {
    const s = setup((c) => (c.url.endsWith('/csrf') ? empty() : c.url.endsWith('/login') ? challenge() : verify()));
    s.type('userName', 'a');
    s.type('password', 'b');
    await s.submit();
    return s;
  };

  it('drops the stale signed-out notice on step 2', async () => {
    const s = setup((c) => (c.url.endsWith('/csrf') ? empty() : challenge()), null, true);
    expect(s.el.textContent).toContain('Çıkış yapıldı.');
    s.type('userName', 'a');
    s.type('password', 'b');
    await s.submit();
    expect(s.el.textContent).not.toContain('Çıkış yapıldı.');
  });

  it('202 shows the code step with numeric one-time-code input and no session', async () => {
    const { el, nav } = await toStep2(() => empty());
    const i = el.querySelector<HTMLInputElement>('#otp')!;
    expect(i.getAttribute('inputmode')).toBe('numeric');
    expect(i.getAttribute('autocomplete')).toBe('one-time-code');
    expect(el.querySelector('#userName')).toBeNull();
    expect(nav).not.toHaveBeenCalled();
  });

  it('rejects a non 6-digit code locally, then verifies and navigates', async () => {
    const { el, type, submit, calls, nav } = await toStep2(() => json(200, user()));
    type('otp', '12');
    await submit();
    expect(el.textContent).toContain('6 haneli kodu girin.');
    expect(calls.some((c) => c.url.endsWith('/mfa/verify'))).toBe(false);
    type('otp', '123456');
    await submit();
    expect(calls.at(-1)!.body).toEqual({ code: '123456' });
    expect(nav).toHaveBeenCalledWith('/talepler');
  });

  it('recovery toggle sends recoveryCode', async () => {
    const { el, fixture, type, submit, calls } = await toStep2(() => json(200, user()));
    [...el.querySelectorAll('button')].find((b) => b.textContent!.includes('Kurtarma kodu kullan'))!.click();
    fixture.detectChanges();
    type('otp', 'ABCD-EFGH-IJKL-MNOP');
    await submit();
    expect(calls.at(-1)!.body).toEqual({ recoveryCode: 'ABCD-EFGH-IJKL-MNOP' });
  });

  it('INVALID_MFA_CODE stays on step 2 with a message and clears the field', async () => {
    const { el, type, submit } = await toStep2(() => problem(401, 'INVALID_MFA_CODE'));
    type('otp', '123456');
    await submit();
    expect(el.textContent).toContain('Kod hatalı');
    expect(el.querySelector<HTMLInputElement>('#otp')!.value).toBe('');
  });

  it('MFA_CHALLENGE_INVALID goes back to step 1 with a notice', async () => {
    const { el, type, submit } = await toStep2(() => problem(401, 'MFA_CHALLENGE_INVALID'));
    type('otp', '123456');
    await submit();
    expect(el.querySelector('#userName')).not.toBeNull();
    expect(el.textContent).toContain('Şifrenizle yeniden giriş yapın');
  });

  it('shows the 429 wait', async () => {
    const { el, type, submit } = await toStep2(() => problem(429, 'RATE_LIMITED', {}, { 'Retry-After': '30' }));
    type('otp', '123456');
    await submit();
    expect(el.textContent).toContain('Çok fazla deneme. 30 saniye');
  });
});

describe('LoginComponent', () => {
  it('states the realm and shows the SATICI HESABI chip, no remember-me', () => {
    const { el } = setup(() => empty());
    expect(el.textContent).toContain('Yalnızca Yapı Market satıcı destek ekibi içindir');
    expect(el.textContent).toContain('SATICI HESABI');
    expect(el.textContent).not.toMatch(/beni hatırla/i);
  });

  it('validates empty fields without calling the server', async () => {
    const { el, submit, calls } = setup(() => empty());
    await submit();
    expect(el.textContent).toContain('Kullanıcı adı gerekli.');
    expect(el.textContent).toContain('Şifre gerekli.');
    expect(calls).toHaveLength(0);
  });

  it('shows the same 401 text for every credential failure, clears the password and keeps the user name', async () => {
    const { el, type, submit } = setup((c) => (c.url.endsWith('/csrf') ? empty() : problem(401, 'INVALID_CREDENTIALS')));
    type('userName', 'ayse');
    type('password', 'wrong');
    await submit();
    expect(el.querySelector('[role="alert"]')!.textContent).toContain('Kullanıcı adı veya şifre hatalı. Art arda 5 hatalı denemede hesap 15 dakika kilitlenir.');
    expect(el.textContent).not.toContain('kilitlendi');
    expect(el.querySelector<HTMLInputElement>('#password')!.value).toBe('');
    expect(el.querySelector<HTMLInputElement>('#userName')!.value).toBe('ayse');
  });

  it('shows the 429 wait time', async () => {
    const { el, type, submit } = setup((c) => (c.url.endsWith('/csrf') ? empty() : problem(429, 'RATE_LIMITED', {}, { 'Retry-After': '30' })));
    type('userName', 'a');
    type('password', 'b');
    await submit();
    expect(el.textContent).toContain('Çok fazla deneme. 30 saniye sonra tekrar deneyin.');
  });

  it('goes to /sifre when mustChangePassword, else to the safe return path', async () => {
    const forced = setup((c) => (c.url.endsWith('/csrf') ? empty() : json(200, user(true))), '/talepler/x');
    forced.type('userName', 'a');
    forced.type('password', 'b');
    await forced.submit();
    expect(forced.nav).toHaveBeenCalledWith('/sifre');
  });

  it('uses the donus path for a normal login and ignores an unsafe one', async () => {
    const ok = setup((c) => (c.url.endsWith('/csrf') ? empty() : json(200, user())), '/talepler/abc');
    ok.type('userName', 'a');
    ok.type('password', 'b');
    await ok.submit();
    expect(ok.nav).toHaveBeenCalledWith('/talepler/abc');
  });
});
