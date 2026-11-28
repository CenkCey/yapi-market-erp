import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError, parseVariantId } from '@yapi/shared-client';
import { readCsrfToken } from './api-client.provider';
import { authGuard } from './auth.guard';
import { describeFailure } from './error-messages';
import { formatTry } from './format';
import { SessionService } from './session.service';

const user = { userId: '1', userName: 'ayse', displayName: 'Ayşe', roles: ['Manager'], permissions: ['Catalog.Read'] };
const problem = (status: number, code: string) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z' });

describe('formatTry', () => {
  it('formats with comma decimals and dot grouping, string only', () => {
    expect(formatTry('245.50')).toBe('245,50 ₺');
    expect(formatTry('1234567.5')).toBe('1.234.567,50 ₺');
    expect(formatTry('0')).toBe('0,00 ₺');
    expect(formatTry('abc')).toBe('abc');
  });
});

describe('parseVariantId (shared-client)', () => {
  it('rejects empty/invalid and accepts digits', () => {
    expect(parseVariantId('')).toBeNull();
    expect(parseVariantId('12a')).toBeNull();
    expect(parseVariantId('0')).toBeNull();
    expect(parseVariantId('2147483648')).toBeNull();
    expect(parseVariantId(' 42 ')).toBe(42);
  });
});

describe('describeFailure', () => {
  it('uses the same message for invalid credentials and lockout', () => {
    expect(describeFailure(problem(401, 'INVALID_CREDENTIALS')).message).toBe(
      describeFailure(problem(401, 'ACCOUNT_LOCKED')).message,
    );
  });
  it('maps VARIANT_NOT_FOUND to the Varyant No message', () => {
    expect(describeFailure(problem(404, 'VARIANT_NOT_FOUND')).message).toBe('Bu Varyant No ile kayıtlı ürün bulunamadı.');
  });
  it('maps disabled, rate limit, validation, unknown code by status and network', () => {
    expect(describeFailure(problem(403, 'ACCOUNT_DISABLED')).message).toContain('devre dışı');
    expect(describeFailure(new ApiError(429, { code: 'RATE_LIMITED' } as never, 30)).message).toContain('30 saniye');
    expect(describeFailure(problem(400, 'VALIDATION_FAILED')).kind).toBe('validation');
    expect(describeFailure(problem(503, 'SERVICE_BUSY')).kind).toBe('busy');
    expect(describeFailure(problem(403, 'SOMETHING_NEW')).kind).toBe('forbidden');
    expect(describeFailure(problem(500, 'SOMETHING_NEW')).kind).toBe('other');
    expect(describeFailure(new NetworkError()).kind).toBe('network');
  });
});

describe('readCsrfToken', () => {
  it('reads the __Host-XSRF-TOKEN cookie', () => {
    expect(readCsrfToken('a=1; __Host-XSRF-TOKEN=tok%3D; b=2')).toBe('tok=');
    expect(readCsrfToken('a=1')).toBeUndefined();
  });
});

describe('SessionService and authGuard', () => {
  function setup(api: Record<string, unknown>) {
    TestBed.configureTestingModule({
      providers: [provideRouter([]), { provide: ApiClient, useValue: api }],
    });
    return TestBed.inject(SessionService);
  }

  it('restores the session via getCurrentUser', async () => {
    const session = setup({ getCurrentUser: vi.fn().mockResolvedValue(user) });
    await session.restore();
    expect(session.isAuthenticated()).toBe(true);
    expect(session.currentUser()?.displayName).toBe('Ayşe');
  });

  it('401 on restore means anonymous', async () => {
    const session = setup({ getCurrentUser: vi.fn().mockRejectedValue(problem(401, 'UNAUTHENTICATED')) });
    await session.restore();
    expect(session.status()).toBe('anonymous');
  });

  it('login sets the user; logout clears and navigates to login', async () => {
    const logout = vi.fn().mockResolvedValue(undefined);
    const session = setup({ login: vi.fn().mockResolvedValue(user), logout });
    await session.login('ayse', 'secret');
    expect(session.isAuthenticated()).toBe(true);
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await session.logout();
    expect(logout).toHaveBeenCalled();
    expect(session.currentUser()).toBeNull();
    expect(nav).toHaveBeenCalledWith(['/giris']);
  });

  it('expire drops an authenticated session and redirects', async () => {
    const session = setup({ login: vi.fn().mockResolvedValue(user) });
    await session.login('a', 'b');
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    session.expire();
    expect(session.status()).toBe('anonymous');
    expect(nav).toHaveBeenCalled();
  });

  it('guard redirects anonymous users to login with returnUrl', async () => {
    const session = setup({ getCurrentUser: vi.fn().mockRejectedValue(problem(401, 'UNAUTHENTICATED')) });
    const result = await TestBed.runInInjectionContext(() => authGuard({} as never, { url: '/urunler/5' } as never));
    expect(String(result)).toBe('/giris?returnUrl=%2Furunler%2F5');
    expect(session.isAuthenticated()).toBe(false);
  });

  it('guard allows authenticated users', async () => {
    setup({ getCurrentUser: vi.fn().mockResolvedValue(user) });
    expect(await TestBed.runInInjectionContext(() => authGuard({} as never, { url: '/urunler' } as never))).toBe(true);
  });
});
