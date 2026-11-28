import { NavController } from '@ionic/angular';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ApiClient, ApiError } from '@yapi/shared-client';
import { API_BASE_URL } from '../core/api-config';
import { LoginComponent } from './login';

async function setup(signIn: unknown, baseUrl: string | null = 'https://erp.example.com') {
  TestBed.configureTestingModule({
    imports: [LoginComponent],
    providers: [
      provideRouter([]),
      { provide: API_BASE_URL, useValue: baseUrl },
      { provide: ApiClient, useValue: { signIn } },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(LoginComponent);
  fixture.detectChanges();
  await fixture.whenStable();
  const el = fixture.nativeElement as HTMLElement;
  async function submit(user: string, pw: string) {
    const u = el.querySelector('#userName') as HTMLInputElement;
    const p = el.querySelector('#password') as HTMLInputElement;
    u.value = user;
    u.dispatchEvent(new Event('input'));
    p.value = pw;
    p.dispatchEvent(new Event('input'));
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await fixture.whenStable();
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    await fixture.whenStable();
  }
  return { el, submit, navigate, component: fixture.componentInstance as unknown as { password: () => string } };
}

describe('LoginComponent', () => {
  it('unconfigured server shows warning and sends no request', async () => {
    const signIn = vi.fn();
    const { el, submit } = await setup(signIn, null);
    expect(el.textContent).toContain('Sunucu adresi ayarlanmamış');
    await submit('a', 'b');
    expect(signIn).not.toHaveBeenCalled();
  });

  it('success navigates to the lookup screen', async () => {
    const user = { userId: '1', userName: 'a', displayName: 'A', roles: [], permissions: [], mustChangePassword: false };
    const { submit, navigate } = await setup(vi.fn().mockResolvedValue(user));
    const setDirection = vi.spyOn(TestBed.inject(NavController), 'setDirection');
    await submit('a', 'pw');
    expect(setDirection).toHaveBeenCalledWith('root', false);
    expect(navigate).toHaveBeenCalledWith(['/ana']);
  });

  it('empty fields are rejected locally', async () => {
    const signIn = vi.fn();
    const { el, submit } = await setup(signIn);
    await submit('', '');
    expect(signIn).not.toHaveBeenCalled();
    expect(el.textContent).toContain('gerekli');
  });

  it('maps API errors and does not echo the password', async () => {
    const err = new ApiError(401, { code: 'INVALID_CREDENTIALS' } as never);
    const { el, submit, component } = await setup(vi.fn().mockRejectedValue(err));
    await submit('a', 'topsecret');
    expect(el.textContent).toContain('Kullanıcı adı veya şifre hatalı');
    expect(el.textContent).not.toContain('topsecret');
    expect(component.password()).toBe('');
  });
});
