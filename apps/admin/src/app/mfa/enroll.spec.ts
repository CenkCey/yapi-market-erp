import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { empty, fakeFetch, flush, json, problem, testProviders } from '../core/helpers';
import { Session } from '../core/session';
import { MfaEnrollComponent } from './enroll';

const me = { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: false };
const enr = { otpauthUri: 'otpauth://totp/x?secret=ABCDEFGHIJKLMNOP', manualKey: 'ABCDEFGHIJKLMNOP', algorithm: 'SHA1', digits: 6, period: 30 };
const codes = Array.from({ length: 10 }, (_, i) => `AAAA-BBBB-CCCC-DD${String(i).padStart(2, '0')}`);

function setup(handler: Parameters<typeof fakeFetch>[0]) {
  const f = fakeFetch(handler);
  TestBed.configureTestingModule({ imports: [MfaEnrollComponent], providers: [provideRouter([]), ...testProviders(f.fetch)] });
  TestBed.inject(Session).user.set(me);
  const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  const fixture = TestBed.createComponent(MfaEnrollComponent);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const type = (id: string, v: string) => {
    const i = el.querySelector<HTMLInputElement>('#' + id)!;
    i.value = v;
    i.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  };
  const submit = async () => {
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    await flush(fixture);
  };
  return { fixture, el, type, submit, nav, calls: f.calls };
}

const ok = (c: { url: string }) =>
  c.url.endsWith('/confirm') ? json(200, { recoveryCodes: codes })
  : c.url.endsWith('/enrollment') ? json(200, enr)
  : c.url.endsWith('/auth/me') ? json(200, { ...me, mfaEnabled: true })
  : empty();

describe('MfaEnrollComponent', () => {
  it('step A requires the password locally, wrong password shows a field error', async () => {
    const { el, type, submit, calls } = setup(() => problem(400, 'VALIDATION_FAILED', { errors: { currentPassword: ['x'] } }));
    await submit();
    expect(el.textContent).toContain('Mevcut şifre gerekli.');
    expect(calls).toHaveLength(0);
    type('mfaPassword', 'bad');
    await submit();
    expect(el.textContent).toContain('Mevcut şifre hatalı.');
    expect(el.querySelector<HTMLInputElement>('#mfaPassword')!.value).toBe('');
  });

  it('step B shows the uri and the key in groups of 4', async () => {
    const { el, type, submit } = setup(ok);
    type('mfaPassword', 'pw');
    await submit();
    expect(el.querySelector<HTMLInputElement>('#otpauth')!.value).toBe(enr.otpauthUri);
    expect(el.querySelector<HTMLInputElement>('#manualKey')!.value).toBe('ABCD EFGH IJKL MNOP');
    expect(el.querySelector('#mfaCode')!.getAttribute('autocomplete')).toBe('one-time-code');
  });

  it('INVALID_MFA_CODE keeps step B; success shows 10 codes once, continue needs the checkbox', async () => {
    let good = false;
    const { el, type, submit, nav, fixture } = setup((c) => (c.url.endsWith('/confirm') && !good ? problem(400, 'INVALID_MFA_CODE') : ok(c)));
    type('mfaPassword', 'pw');
    await submit();
    type('mfaCode', '000000');
    await submit();
    expect(el.textContent).toContain('Kod hatalı');
    good = true;
    type('mfaCode', '123456');
    await submit();
    expect(el.querySelectorAll('#recoveryCodes li')).toHaveLength(10);
    expect(el.querySelector('#otpauth')).toBeNull();
    const go = [...el.querySelectorAll('button')].find((b) => b.textContent!.includes('Kaydettim, devam et'))!;
    expect(go.disabled).toBe(true);
    const box = el.querySelector<HTMLInputElement>('#saved')!;
    box.checked = true;
    box.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(go.disabled).toBe(false);
    await submit();
    expect(nav).toHaveBeenCalledWith('/talepler');
  });

  it('never writes secrets to web storage', async () => {
    const { type, submit } = setup(ok);
    type('mfaPassword', 'pw');
    await submit();
    expect(JSON.stringify({ ...localStorage })).not.toContain('ABCDEFGH');
    expect(JSON.stringify({ ...sessionStorage })).not.toContain('ABCDEFGH');
  });
});

describe('MfaEnrollComponent hardening', () => {
  const run = async (handler: Parameters<typeof fakeFetch>[0]) => {
    const s = setup(handler);
    s.type('mfaPassword', 'pw');
    await s.submit();
    return s;
  };

  it('keeps recovery codes out of storage and console, sends CSRF, clears them after finish and on destroy', async () => {
    const spies = (['log', 'info', 'warn', 'error'] as const).map((m) => vi.spyOn(console, m));
    const { el, type, submit, fixture, calls } = await run(ok);
    type('mfaCode', '123456');
    await submit();
    expect(calls.filter((c) => c.method === 'POST').every((c) => c.headers['X-XSRF-PLATFORM'] === 'tok')).toBe(true);
    expect(JSON.stringify({ ...localStorage, ...sessionStorage })).not.toContain('AAAA-BBBB');
    spies.forEach((s) => expect(JSON.stringify(s.mock.calls)).not.toContain('AAAA-BBBB'));
    expect(document.activeElement).toBe(el.querySelector('h1'));
    const c = fixture.componentInstance as unknown as { recoveryCodes(): string[] | null };
    expect(c.recoveryCodes()).toHaveLength(10);
    fixture.destroy();
    expect(c.recoveryCodes()).toBeNull();
    spies.forEach((s) => s.mockRestore());
  });

  it('clears the codes after Kaydettim, devam et', async () => {
    const { el, type, submit, fixture } = await run(ok);
    type('mfaCode', '123456');
    await submit();
    const box = el.querySelector<HTMLInputElement>('#saved')!;
    box.checked = true;
    box.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    await submit();
    expect(el.querySelector('#recoveryCodes')).toBeNull();
  });

  it('shows the 429 wait', async () => {
    const a = await run((c) => (c.url.endsWith('/enrollment') ? problem(429, 'RATE_LIMITED', {}, { 'Retry-After': '30' }) : empty()));
    expect(a.el.textContent).toContain('Çok fazla deneme. 30 saniye');
  });

  it('NOT_STARTED returns to step A', async () => {
    const b = await run((c) => (c.url.endsWith('/confirm') ? problem(409, 'MFA_ENROLLMENT_NOT_STARTED') : ok(c)));
    b.type('mfaCode', '123456');
    await b.submit();
    expect(b.el.textContent).toContain('Kurulum süresi doldu');
    expect(b.el.querySelector('#mfaPassword')).not.toBeNull();
  });

  it('ALREADY_ENABLED shows the info notice', async () => {
    const c2 = await run(() => problem(409, 'MFA_ALREADY_ENABLED'));
    expect(c2.el.textContent).toContain('zaten açık');
  });
});
