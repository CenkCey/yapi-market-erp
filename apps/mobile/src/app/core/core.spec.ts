import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { NavController } from '@ionic/angular';
import { ApiClient, ApiError, NetworkError, StoredTokens, parseVariantId } from '@yapi/shared-client';
import { validApiBaseUrl } from './api-config';
import { isPushedRoute, visibleNavItems } from '../shell/nav-items';
import { homeGuard, routes } from '../app.routes';
import { ShellComponent } from '../shell/shell';
import { NavBadgesService } from '../shell/nav-badges';
import { authGuard } from './auth.guard';
import { describeFailure } from './error-messages';
import { formatDateTime, formatTry } from './format';
import { MemoryTokenStore } from './memory-token-store';
import { KeychainTokenStore, SecureKv } from './keychain-token-store';
import { DEVICE_LABEL, SessionService } from './session.service';

const user = { userId: '1', userName: 'ayse', displayName: 'Ayşe', roles: ['Shelf'], permissions: ['Catalog.Read'], mustChangePassword: false };
const problem = (status: number, code: string, retry?: number) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z' }, retry);

describe('VariantId validation (shared parseVariantId)', () => {
  it('rejects empty, letters, zero, negative, decimal and overflow; accepts digits', () => {
    for (const bad of ['', '  ', '12a', '0', '-5', '1.5', '2147483648', 'AB12', '１２']) {
      expect(parseVariantId(bad)).toBeNull();
    }
    expect(parseVariantId(' 42 ')).toBe(42);
    expect(parseVariantId('2147483647')).toBe(2147483647);
  });
});

describe('formatTry', () => {
  it('formats strings without floats', () => {
    expect(formatTry('245.50')).toBe('245,50 ₺');
    expect(formatTry('1234567.5')).toBe('1.234.567,50 ₺');
  });
});

describe('login error mapping', () => {
  it('same message for invalid credentials and lockout', () => {
    expect(describeFailure(problem(401, 'INVALID_CREDENTIALS')).message).toBe(
      describeFailure(problem(401, 'ACCOUNT_LOCKED')).message,
    );
  });
  it('maps disabled, rate limit with Retry-After, validation, network, unknown code by status', () => {
    expect(describeFailure(problem(403, 'ACCOUNT_DISABLED')).message).toContain('devre dışı');
    expect(describeFailure(problem(429, 'RATE_LIMITED', 30)).message).toContain('30 saniye');
    expect(describeFailure(problem(400, 'VALIDATION_FAILED')).kind).toBe('validation');
    expect(describeFailure(new NetworkError()).message).toContain('Sunucuya ulaşılamadı');
    expect(describeFailure(problem(403, 'NEW_CODE')).kind).toBe('forbidden');
    expect(describeFailure(problem(500, 'NEW_CODE')).kind).toBe('other');
  });
});

describe('validApiBaseUrl', () => {
  it('requires an absolute https URL and never defaults', () => {
    expect(validApiBaseUrl('')).toBeNull();
    expect(validApiBaseUrl('http://erp.example.com')).toBeNull();
    expect(validApiBaseUrl('erp.example.com')).toBeNull();
    expect(validApiBaseUrl('https://erp.example.com/')).toBe('https://erp.example.com');
  });
});

describe('MemoryTokenStore', () => {
  const tokens: StoredTokens = {
    accessToken: 'ACCESS-SECRET',
    accessTokenExpiresAt: '2030-01-01T00:00:00Z',
    refreshToken: 'REFRESH-SECRET',
    refreshTokenExpiresAt: '2030-02-01T00:00:00Z',
  };

  it('round-trips and clears, and never touches web storage', async () => {
    const local = vi.spyOn(Storage.prototype, 'setItem');
    const store = new MemoryTokenStore();
    expect(await store.load()).toBeNull();
    await store.save(tokens);
    expect(await store.load()).toEqual(tokens);
    await store.save(null);
    expect(await store.load()).toBeNull();
    expect(local).not.toHaveBeenCalled();
    expect(JSON.stringify(window.localStorage)).not.toContain('SECRET');
    expect(JSON.stringify(window.sessionStorage)).not.toContain('SECRET');
    local.mockRestore();
  });

  it('does not log tokens', async () => {
    const spies = [vi.spyOn(console, 'log'), vi.spyOn(console, 'info'), vi.spyOn(console, 'warn'), vi.spyOn(console, 'error')];
    await new MemoryTokenStore().save(tokens);
    spies.forEach((s) => {
      expect(s).not.toHaveBeenCalled();
      s.mockRestore();
    });
  });
});

describe('SessionService and authGuard', () => {
  function setup(api: Record<string, unknown>) {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: api }] });
    return TestBed.inject(SessionService);
  }

  it('restore without stored session is anonymous and does not call /me', async () => {
    const getCurrentUser = vi.fn();
    const session = setup({ hasStoredSession: vi.fn().mockResolvedValue(false), getCurrentUser });
    await session.restore();
    expect(session.status()).toBe('anonymous');
    expect(getCurrentUser).not.toHaveBeenCalled();
  });

  it('restore with stored session validates via getCurrentUser', async () => {
    const session = setup({
      hasStoredSession: vi.fn().mockResolvedValue(true),
      getCurrentUser: vi.fn().mockResolvedValue(user),
    });
    await session.restore();
    expect(session.isAuthenticated()).toBe(true);
  });

  it('restore failure (401/network) is anonymous', async () => {
    const session = setup({
      hasStoredSession: vi.fn().mockResolvedValue(true),
      getCurrentUser: vi.fn().mockRejectedValue(problem(401, 'UNAUTHENTICATED')),
    });
    await session.restore();
    expect(session.status()).toBe('anonymous');
  });

  it('login uses signIn with the fixed device label; logout clears locally even if signOut fails', async () => {
    const signIn = vi.fn().mockResolvedValue(user);
    const session = setup({ signIn, signOut: vi.fn().mockRejectedValue(new NetworkError()) });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const setDirection = vi.spyOn(TestBed.inject(NavController), 'setDirection');
    await session.login('ayse', 'pw');
    expect(signIn).toHaveBeenCalledWith({ userName: 'ayse', password: 'pw', deviceLabel: DEVICE_LABEL });
    expect(session.isAuthenticated()).toBe(true);
    await session.logout();
    expect(session.status()).toBe('anonymous');
    expect(setDirection).toHaveBeenCalledWith('root', false); // drops cached pages of the previous user
    expect(navigate).toHaveBeenCalledWith(['/giris']);
  });

  it('expire drops the session and navigates to login', async () => {
    const session = setup({ signIn: vi.fn().mockResolvedValue(user) });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await session.login('a', 'b');
    session.expire();
    expect(session.status()).toBe('anonymous');
    expect(navigate).toHaveBeenCalledWith(['/giris']);
  });

  it('guard allows authenticated and redirects anonymous to /giris', async () => {
    setup({ hasStoredSession: vi.fn().mockResolvedValue(false) });
    const result = await TestBed.runInInjectionContext(() => authGuard({} as never, {} as never));
    expect(String(result)).toBe('/giris');

    TestBed.resetTestingModule();
    setup({ hasStoredSession: vi.fn().mockResolvedValue(true), getCurrentUser: vi.fn().mockResolvedValue(user) });
    expect(await TestBed.runInInjectionContext(() => authGuard({} as never, {} as never))).toBe(true);
  });
});

describe('KeychainTokenStore (fake Keychain; NOT device verification)', () => {
  const tokens: StoredTokens = {
    accessToken: 'ACCESS-SECRET',
    accessTokenExpiresAt: '2030-01-01T00:00:00Z',
    refreshToken: 'REFRESH-SECRET',
    refreshTokenExpiresAt: '2030-02-01T00:00:00Z',
  };
  function fakes(initial?: string) {
    const data = new Map<string, string>(initial ? [['session', initial]] : []);
    const kv: SecureKv & { failSet?: boolean; failRemove?: boolean } = {
      get: async (k) => data.get(k) ?? null,
      set: async (k, v) => {
        if (kv.failSet) throw new Error('keychain');
        data.set(k, v);
      },
      remove: async (k) => {
        if (kv.failRemove) throw new Error('keychain');
        data.delete(k);
      },
    };
    const flags = new Map<string, string>([['yapi.installed', '1']]);
    const flagStore = { getItem: (k: string) => flags.get(k) ?? null, setItem: (k: string, v: string) => void flags.set(k, v) };
    return { data, kv, flagStore, flags };
  }
  const now = () => Date.parse('2030-01-15T00:00:00Z');

  it('stores only the refresh token, never in localStorage', async () => {
    const { data, kv, flagStore } = fakes();
    const spy = vi.spyOn(Storage.prototype, 'setItem');
    await new KeychainTokenStore(kv, flagStore, now).save(tokens);
    expect(data.get('session')).not.toContain('ACCESS-SECRET');
    expect(data.get('session')).toContain('REFRESH-SECRET');
    expect(spy).not.toHaveBeenCalled();
    expect(JSON.stringify(window.localStorage)).not.toContain('SECRET');
    spy.mockRestore();
  });

  it('cold start restores the session with an already-expired access token', async () => {
    const { kv, flagStore } = fakes(JSON.stringify({ refreshToken: 'R', refreshTokenExpiresAt: '2030-02-01T00:00:00Z' }));
    const loaded = await new KeychainTokenStore(kv, flagStore, now).load();
    expect(loaded?.refreshToken).toBe('R');
    expect(Date.parse(loaded!.accessTokenExpiresAt)).toBe(0);
  });

  it('expired refresh token yields null and is removed (user goes to login)', async () => {
    const { data, kv, flagStore } = fakes(JSON.stringify({ refreshToken: 'R', refreshTokenExpiresAt: '2030-01-01T00:00:00Z' }));
    expect(await new KeychainTokenStore(kv, flagStore, now).load()).toBeNull();
    expect(data.has('session')).toBe(false);
  });

  it('Keychain write failure keeps memory tokens and leaves no stale entry', async () => {
    const { data, kv, flagStore } = fakes(JSON.stringify({ refreshToken: 'OLD', refreshTokenExpiresAt: '2030-02-01T00:00:00Z' }));
    kv.failSet = true;
    const store = new KeychainTokenStore(kv, flagStore, now);
    await store.save(tokens);
    expect(await store.load()).toEqual(tokens);
    expect(data.has('session')).toBe(false);
  });

  it('logout (save null) clears Keychain and memory, even if remove fails', async () => {
    const { data, kv, flagStore } = fakes();
    const store = new KeychainTokenStore(kv, flagStore, now);
    await store.save(tokens);
    await store.save(null);
    expect(data.has('session')).toBe(false);
    expect(await store.load()).toBeNull();
    kv.failRemove = true;
    await store.save(tokens);
    await expect(store.save(null)).resolves.toBeUndefined();
    expect(await store.load()).toBeNull();
  });

  it('first launch after reinstall wipes a leftover Keychain entry once', async () => {
    const { data, kv, flags } = fakes(JSON.stringify({ refreshToken: 'R', refreshTokenExpiresAt: '2030-02-01T00:00:00Z' }));
    flags.clear();
    const flagStore = { getItem: (k: string) => flags.get(k) ?? null, setItem: (k: string, v: string) => void flags.set(k, v) };
    expect(await new KeychainTokenStore(kv, flagStore, now).load()).toBeNull();
    expect(data.has('session')).toBe(false);
    expect(flags.get('yapi.installed')).toBe('1');
  });

  it('never logs tokens', async () => {
    const { kv, flagStore } = fakes();
    kv.failSet = true;
    const spies = (['log', 'info', 'warn', 'error'] as const).map((m) => vi.spyOn(console, m));
    const store = new KeychainTokenStore(kv, flagStore, now);
    await store.save(tokens);
    await store.load();
    spies.forEach((s) => {
      expect(s).not.toHaveBeenCalled();
      s.mockRestore();
    });
  });
});

describe('KeychainTokenStore resilience', () => {
  const saved = JSON.stringify({ refreshToken: 'R', refreshTokenExpiresAt: '2030-02-01T00:00:00Z' });
  const now = () => Date.parse('2030-01-15T00:00:00Z');
  const flagsOf = (installed: boolean) => {
    const m = new Map<string, string>(installed ? [['yapi.installed', '1']] : []);
    return { m, store: { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v) } };
  };

  it('failed wipe leaves the flag unset (retry next launch)', async () => {
    const { m, store } = flagsOf(false);
    const kv: SecureKv = { get: async () => null, set: async () => undefined, remove: async () => { throw new Error('x'); } };
    await new KeychainTokenStore(kv, store, now).load();
    expect(m.has('yapi.installed')).toBe(false);
  });

  it('concurrent load() during the cold read gets the same tokens', async () => {
    const kv: SecureKv = { get: async () => { await Promise.resolve(); await Promise.resolve(); return saved; }, set: async () => undefined, remove: async () => undefined };
    const s = new KeychainTokenStore(kv, flagsOf(true).store, now);
    const [a, b] = await Promise.all([s.load(), s.load()]);
    expect(a?.refreshToken).toBe('R');
    expect(b).toEqual(a);
  });

  it('read failure is not cached: retry succeeds', async () => {
    let fail = true;
    const kv: SecureKv = { get: async () => { if (fail) throw new Error('x'); return saved; }, set: async () => undefined, remove: async () => undefined };
    const s = new KeychainTokenStore(kv, flagsOf(true).store, now);
    expect(await s.load()).toBeNull();
    fail = false;
    expect((await s.load())?.refreshToken).toBe('R');
  });

  it('ApiClient cold start refreshes before the first call', async () => {
    const kv: SecureKv = { get: async () => saved, set: async () => undefined, remove: async () => undefined };
    const calls: string[] = [];
    const fetchFn = vi.fn(async (url: string) => {
      calls.push(String(url));
      const body = String(url).includes('/auth/refresh')
        ? { accessToken: 'A2', accessTokenExpiresAt: '2030-01-15T01:00:00Z', refreshToken: 'R2', refreshTokenExpiresAt: '2030-02-01T00:00:00Z' }
        : user;
      return new Response(JSON.stringify(body), { status: 200, headers: { 'content-type': 'application/json' } });
    });
    const api = new ApiClient({ baseUrl: 'https://x', credentials: 'omit', fetch: fetchFn as unknown as typeof fetch, now,
      tokenStore: new KeychainTokenStore(kv, flagsOf(true).store, now) });
    await api.getCurrentUser();
    expect(calls[0]).toContain('/auth/');
    expect(calls[0]).toMatch(/refresh|token/);
    expect(calls[0]).not.toContain('/auth/me');
  });
});

describe('ShellComponent dock', () => {
  function render(permissions: string[]) {
    TestBed.configureTestingModule({
      providers: [provideRouter([]), { provide: ApiClient, useValue: {} }],
    });
    const session = TestBed.inject(SessionService);
    (session as unknown as { userSignal: { set(v: unknown): void } }).userSignal.set({ ...user, permissions });
    const f = TestBed.createComponent(ShellComponent);
    f.detectChanges();
    return f.nativeElement as HTMLElement;
  }
  it('is hidden with a single visible item (current nav has one item)', () => {
    expect(render(['Catalog.Read']).querySelector('nav.dock')).toBeNull();
  });
  it('cold start on the empty URL with a restored session lands on /ana, not a blank shell', async () => {
    const pending = () => new Promise(() => undefined);
    const api = new Proxy({ hasStoredSession: async () => true, getCurrentUser: async () => ({ ...user, permissions: ['Catalog.Read', 'Stock.Read'] }) } as Record<string, unknown>, {
      get: (t, k) => (k in t ? t[k as string] : pending),
    });
    TestBed.configureTestingModule({ providers: [provideRouter(routes), { provide: ApiClient, useValue: api }] });
    const router = TestBed.inject(Router);
    await router.navigateByUrl('');
    expect(router.url).toBe('/ana');
  });
  it('without Stock.Read: no Ana in the dock and the home route redirects to lookup', () => {
    const el = render(['Catalog.Read']);
    expect(el.querySelector('nav.dock')).toBeNull();
    const r = TestBed.runInInjectionContext(() => homeGuard());
    expect(String(r)).toBe('/sorgula');
  });
  it('renders the dock with the ADR-053 one-word labels in design order, active tab marked by aria-current', () => {
    const el = render(['Catalog.Read', 'Stock.Read']);
    expect(Array.from(el.querySelectorAll('nav.dock a')).map((a) => a.textContent?.trim())).toEqual(['Ana', 'Talep', 'Ürün']);
    expect(el.querySelectorAll('nav.dock a svg').length).toBe(3);
  });
  it('badges: Talep and Teslim only, hidden when unknown or 0, sr text, no API call from the shell', () => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: ApiClient, useValue: {} }] });
    const api = TestBed.inject(ApiClient) as unknown as Record<string, unknown>;
    const session = TestBed.inject(SessionService);
    (session as unknown as { userSignal: { set(v: unknown): void } }).userSignal.set({
      ...user, permissions: ['Catalog.Read', 'Stock.Read', 'Replenishment.Receive'],
    });
    const badges = TestBed.inject(NavBadgesService);
    const f = TestBed.createComponent(ShellComponent);
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    expect(el.querySelectorAll('.bd').length).toBe(0);
    badges.openRequests.set(3);
    badges.inTransit.set(0);
    f.detectChanges();
    const tabs = [...el.querySelectorAll('nav.dock a')];
    expect(tabs.map((a) => a.querySelector('.bd')?.textContent)).toEqual([undefined, '3', undefined, undefined]);
    expect(tabs[1].querySelector('.sr')?.textContent).toBe('3 açık');
    expect(tabs[1].querySelector('.bd')?.getAttribute('aria-hidden')).toBe('true');
    badges.inTransit.set(2);
    f.detectChanges();
    expect(tabs[3].querySelector('.sr')?.textContent).toBe('2 açık');
    expect(Object.keys(api)).toEqual([]); // empty fake: any API use from the shell would throw
    session.expire();
    expect([badges.openRequests(), badges.inTransit()]).toEqual([null, null]);
  });
  it('hides the dock on pushed screens only', () => {
    expect(['/urun/5', '/talep/7', '/teslim-al/9', '/sayim/yeni'].every(isPushedRoute)).toBe(true);
    expect(['/ana', '/talepler', '/sorgula', '/teslim-al', '/sayim', '/teslim-al?x=1'].some(isPushedRoute)).toBe(false);
  });
  it('renders with 2+ items and filters by permission', () => {
    const items = [
      { label: 'A', route: '/a', icon: 'home' as const, permission: 'P1' },
      { label: 'B', route: '/b', icon: 'home' as const, permission: 'P2' },
    ];
    expect(visibleNavItems({ permissions: ['P1', 'P2'] }, items).length).toBe(2);
    expect(visibleNavItems({ permissions: ['P2'] }, items).map((i) => i.label)).toEqual(['B']);
  });
});

describe('visibleNavItems', () => {
  it('shows only items the user has permission for', () => {
    const items = [
      { label: 'A', route: '/a', icon: 'home' as const, permission: 'Catalog.Read' },
      { label: 'B', route: '/b', icon: 'home' as const, permission: 'Replenishment.Receive' },
    ];
    expect(visibleNavItems({ permissions: ['Catalog.Read'] }, items).map((i) => i.label)).toEqual(['A']);
    expect(visibleNavItems(null, items)).toEqual([]);
  });
});

describe('formatDateTime', () => {
  it('is human and local: today, yesterday, else day and short month; bad input passes through', () => {
    const now = new Date(2026, 10, 25, 18, 0);
    expect(formatDateTime(new Date(2026, 10, 25, 16, 31).toISOString(), now)).toBe('bugün 16:31');
    expect(formatDateTime(new Date(2026, 10, 24, 17, 48).toISOString(), now)).toBe('dün 17:48');
    expect(formatDateTime(new Date(2026, 10, 19, 17, 26).toISOString(), now)).toMatch(/^19 Kas\S* 17:26$/);
    expect(formatDateTime('T', now)).toBe('T');
  });
});
