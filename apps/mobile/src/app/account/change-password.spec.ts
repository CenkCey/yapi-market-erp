import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { NavController } from '@ionic/angular';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { ConnectivityService } from '../core/connectivity';
import { mustChangeGuard } from '../core/auth.guard';
import { SessionService } from '../core/session.service';
import { ChangePasswordComponent } from './change-password';

// Fakes only (mocked ApiClient/SessionService): NOT device/simulator verification.
const err = (status: number, problem: Record<string, unknown> = {}, retry?: number) => new ApiError(status, problem as never, retry);
const offline = signal(false);

async function setup(api: Record<string, unknown>, mustChange = true) {
  offline.set(false);
  const refresh = vi.fn().mockResolvedValue(undefined);
  const expire = vi.fn();
  const setDirection = vi.fn();
  TestBed.configureTestingModule({
    imports: [ChangePasswordComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      { provide: NavController, useValue: { setDirection } },
      { provide: ConnectivityService, useValue: { offline: offline.asReadonly() } },
      { provide: SessionService, useValue: { currentUser: () => ({ userName: 'ayse', mustChangePassword: mustChange }), refresh, expire, logout: vi.fn() } },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const f = TestBed.createComponent(ChangePasswordComponent);
  const el = f.nativeElement as HTMLElement;
  const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
  await settle();
  const type = async (id: string, v: string) => { const i = el.querySelector('#' + id) as HTMLInputElement; i.value = v; i.dispatchEvent(new Event('input')); await settle(); };
  const fillSubmit = async (cur = 'eski-sifre', nw = 'yeni-sifre-123', rep = nw) => {
    await type('cp-current', cur); await type('cp-next', nw); await type('cp-repeat', rep);
    (el.querySelector('button[type=submit]') as HTMLButtonElement).click();
    await settle();
  };
  const val = (id: string) => (el.querySelector('#' + id) as HTMLInputElement).value;
  return { el, settle, fillSubmit, val, refresh, expire, navigate, setDirection, f };
}

describe('mustChangeGuard', () => {
  const run = (user: unknown, url: string) => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: SessionService, useValue: { currentUser: () => user } }] });
    return TestBed.runInInjectionContext(() => mustChangeGuard({} as never, { url } as never, ) as unknown);
  };
  it('redirects every route but /sifre to /sifre while mustChangePassword', () => {
    expect(String(run({ mustChangePassword: true }, '/ana'))).toBe('/sifre');
    TestBed.resetTestingModule();
    expect(run({ mustChangePassword: true }, '/sifre')).toBe(true);
    TestBed.resetTestingModule();
    expect(run({ mustChangePassword: false }, '/ana')).toBe(true);
  });
});

describe('ChangePasswordComponent', () => {
  it('success: clears fields, reloads /auth/me, root navigation to Home', async () => {
    const change = vi.fn().mockResolvedValue(undefined);
    const t = await setup({ changeOwnPassword: change });
    await t.fillSubmit();
    expect(change).toHaveBeenCalledWith({ currentPassword: 'eski-sifre', newPassword: 'yeni-sifre-123' });
    expect(t.refresh).toHaveBeenCalledTimes(1);
    expect(t.setDirection).toHaveBeenCalledWith('root', false);
    expect(t.navigate).toHaveBeenCalledWith(['/ana']);
    expect(t.val('cp-current') + t.val('cp-next') + t.val('cp-repeat')).toBe('');
  });

  it('success but /auth/me reload fails: ends the session instead of looping back to the form', async () => {
    const t = await setup({ changeOwnPassword: vi.fn().mockResolvedValue(undefined) });
    t.refresh.mockRejectedValueOnce(new Error('offline'));
    await t.fillSubmit();
    expect(t.expire).toHaveBeenCalledTimes(1);
    expect(t.navigate).not.toHaveBeenCalledWith(['/ana']);
  });

  it('mismatch is caught locally and sends nothing', async () => {
    const change = vi.fn();
    const t = await setup({ changeOwnPassword: change });
    await t.fillSubmit('a', 'yeni-sifre-123', 'baska');
    expect(change).not.toHaveBeenCalled();
    expect(t.el.textContent).toContain('Şifreler aynı değil.');
  });

  it.each([
    ['wrong current', err(400, { code: 'VALIDATION_FAILED', errors: { currentPassword: ['x'] } }), 'Mevcut şifre yanlış'],
    ['rejected', err(400, { code: 'PASSWORD_REJECTED', reasons: ['TooCommon', 'SameAsCurrent'] }), 'çok yaygın'],
    ['validation 422', err(422, { code: 'VALIDATION_FAILED' }), 'geçersiz'],
    ['429', err(429, { code: 'RATE_LIMITED' }, 30), '30 saniye'],
    ['network', new NetworkError(), 'değişmemiş olabilir'],
  ])('maps %s and clears the passwords', async (_n, e, text) => {
    const t = await setup({ changeOwnPassword: vi.fn().mockRejectedValue(e) });
    await t.fillSubmit();
    expect(t.el.textContent).toContain(text);
    expect(t.val('cp-next')).toBe('');
    expect(t.navigate).not.toHaveBeenCalled();
  });

  it('401 expires the session', async () => {
    const t = await setup({ changeOwnPassword: vi.fn().mockRejectedValue(err(401)) });
    await t.fillSubmit();
    expect(t.expire).toHaveBeenCalled();
  });

  it('submit is disabled while offline and a forced user has no back link', async () => {
    const change = vi.fn();
    const t = await setup({ changeOwnPassword: change });
    offline.set(true);
    await t.settle();
    expect((t.el.querySelector('button[type=submit]') as HTMLButtonElement).disabled).toBe(true);
    await t.fillSubmit();
    expect(change).not.toHaveBeenCalled();
    expect(t.el.querySelector('a.bk')).toBeNull();
  });
});
