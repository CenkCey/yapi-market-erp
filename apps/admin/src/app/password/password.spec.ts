import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { empty, fakeFetch, flush, json, problem, testProviders } from '../core/helpers';
import { Session } from '../core/session';
import { PasswordComponent } from './password';

function setup(handler: Parameters<typeof fakeFetch>[0], mustChange = false) {
  const f = fakeFetch(handler);
  TestBed.configureTestingModule({ imports: [PasswordComponent], providers: [provideRouter([]), ...testProviders(f.fetch)] });
  TestBed.inject(Session).user.set({ userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: mustChange, mfaEnabled: true });
  const fixture = TestBed.createComponent(PasswordComponent);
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
  const fill = () => { type('currentPassword', 'old'); type('newPassword', 'new-pass'); type('againPassword', 'new-pass'); };
  return { fixture, el, type, submit, fill, calls: f.calls };
}

describe('PasswordComponent', () => {
  it('forced variant has its own heading and no back link', () => {
    const { el } = setup(() => empty(), true);
    expect(el.querySelector('h1')!.textContent).toContain('Şifrenizi belirleyin');
    expect(el.querySelector('.btn-back')).toBeNull();
  });

  it('checks the repeat locally and does not call the server', async () => {
    const { el, type, submit, calls } = setup(() => empty());
    type('currentPassword', 'old');
    type('newPassword', 'a');
    type('againPassword', 'b');
    await submit();
    expect(el.textContent).toContain('Şifreler aynı değil.');
    expect(calls).toHaveLength(0);
  });

  it('renders every PASSWORD_REJECTED reason at once and clears the fields', async () => {
    const { el, fill, submit } = setup((c) => (c.url.endsWith('/csrf') ? empty() : problem(400, 'PASSWORD_REJECTED', { reasons: ['TooShort', 'ContainsUserName', 'Weird'] })));
    fill();
    await submit();
    const t = el.textContent!;
    expect(t).toContain('Çok kısa.');
    expect(t).toContain('Kullanıcı adınızı içeremez.');
    expect(t).toContain('Şifre politikasına uymuyor.');
    expect(el.querySelector<HTMLInputElement>('#newPassword')!.value).toBe('');
  });

  it('shows the wrong-current-password field error with the lockout note', async () => {
    const { el, fill, submit } = setup((c) => (c.url.endsWith('/csrf') ? empty() : problem(400, 'VALIDATION_FAILED', { errors: { currentPassword: ['x'] } })));
    fill();
    await submit();
    expect(el.textContent).toContain('Mevcut şifre hatalı.');
    expect(el.textContent).toContain('Hatalı denemeler hesabı kilitleyebilir (5 deneme).');
  });

  it('voluntary success says other sessions were closed', async () => {
    const { el, fill, submit } = setup((c) => (c.url.endsWith('/csrf') ? empty() : c.url.endsWith('/password') ? empty() : json(200, {})));
    fill();
    await submit();
    expect(el.textContent).toContain('Diğer oturumlarınız kapatıldı.');
  });
});
