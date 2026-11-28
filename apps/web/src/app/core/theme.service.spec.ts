import { TestBed } from '@angular/core/testing';
import { THEME_STORAGE_KEY, ThemeService, themeLabel } from './theme.service';

interface FakeMql {
  matches: boolean;
  addEventListener: ReturnType<typeof vi.fn>;
  removeEventListener: ReturnType<typeof vi.fn>;
  fire: (matches: boolean) => void;
}

function stubMatchMedia(initial: boolean): FakeMql {
  const listeners = new Set<(e: MediaQueryListEvent) => void>();
  const mql: FakeMql = {
    matches: initial,
    addEventListener: vi.fn((_type: string, l: (e: MediaQueryListEvent) => void) => listeners.add(l)),
    removeEventListener: vi.fn((_type: string, l: (e: MediaQueryListEvent) => void) => listeners.delete(l)),
    fire: (matches: boolean) => {
      mql.matches = matches;
      listeners.forEach((l) => l({ matches } as MediaQueryListEvent));
    },
  };
  Object.defineProperty(window, 'matchMedia', { configurable: true, writable: true, value: vi.fn(() => mql) });
  return mql;
}

function removeMatchMedia() {
  Object.defineProperty(window, 'matchMedia', { configurable: true, writable: true, value: undefined });
}

const root = () => document.documentElement;

describe('ThemeService', () => {
  beforeEach(() => {
    window.localStorage.clear();
    root().removeAttribute('data-theme');
    root().style.colorScheme = '';
  });

  afterEach(() => {
    vi.restoreAllMocks();
    removeMatchMedia();
    window.localStorage.clear();
    root().removeAttribute('data-theme');
    root().style.colorScheme = '';
  });

  function create() {
    const service = TestBed.inject(ThemeService);
    TestBed.tick();
    return service;
  }

  it('defaults to the system preference and resolves light when the system is light', () => {
    stubMatchMedia(false);
    const service = create();
    expect(service.preference()).toBe('system');
    expect(service.resolved()).toBe('light');
    expect(root().getAttribute('data-theme')).toBe('light');
    expect(root().style.colorScheme).toBe('light');
  });

  it('resolves dark from the system when there is no stored value', () => {
    stubMatchMedia(true);
    const service = create();
    expect(service.resolved()).toBe('dark');
    expect(root().getAttribute('data-theme')).toBe('dark');
  });

  it('a stored value wins over the system preference', () => {
    stubMatchMedia(true);
    window.localStorage.setItem(THEME_STORAGE_KEY, 'light');
    const service = create();
    expect(service.preference()).toBe('light');
    expect(service.resolved()).toBe('light');
    expect(root().getAttribute('data-theme')).toBe('light');
  });

  it('ignores a corrupt stored value', () => {
    stubMatchMedia(false);
    window.localStorage.setItem(THEME_STORAGE_KEY, 'purple');
    expect(create().preference()).toBe('system');
  });

  it('works when reading storage throws', () => {
    stubMatchMedia(true);
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    const service = create();
    expect(service.preference()).toBe('system');
    expect(service.resolved()).toBe('dark');
  });

  it('still applies the preference when writing storage throws', () => {
    stubMatchMedia(false);
    const service = create();
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('quota');
    });
    expect(() => service.setPreference('dark')).not.toThrow();
    TestBed.tick();
    expect(service.resolved()).toBe('dark');
    expect(root().getAttribute('data-theme')).toBe('dark');
  });

  it('works without matchMedia (jsdom): system resolves to light', () => {
    removeMatchMedia();
    const service = create();
    expect(service.resolved()).toBe('light');
    service.setPreference('dark');
    TestBed.tick();
    expect(root().getAttribute('data-theme')).toBe('dark');
  });

  it('a system change updates the theme only while the preference is system', () => {
    const mql = stubMatchMedia(false);
    const service = create();
    mql.fire(true);
    TestBed.tick();
    expect(service.resolved()).toBe('dark');
    expect(root().getAttribute('data-theme')).toBe('dark');

    service.setPreference('light');
    TestBed.tick();
    mql.fire(true);
    TestBed.tick();
    expect(service.resolved()).toBe('light');
    expect(root().getAttribute('data-theme')).toBe('light');
  });

  it('persists light and dark, removes the key for system, and sets the attribute', () => {
    stubMatchMedia(false);
    const service = create();
    service.setPreference('dark');
    TestBed.tick();
    expect(window.localStorage.getItem(THEME_STORAGE_KEY)).toBe('dark');
    expect(root().getAttribute('data-theme')).toBe('dark');
    expect(root().style.colorScheme).toBe('dark');

    service.setPreference('light');
    TestBed.tick();
    expect(window.localStorage.getItem(THEME_STORAGE_KEY)).toBe('light');
    expect(root().getAttribute('data-theme')).toBe('light');

    service.setPreference('system');
    TestBed.tick();
    expect(window.localStorage.getItem(THEME_STORAGE_KEY)).toBeNull();
    expect(service.preference()).toBe('system');
  });

  it('listens to the media query only in system mode and removes the listener on destroy', () => {
    const mql = stubMatchMedia(false);
    const service = create();
    expect(mql.addEventListener).toHaveBeenCalledTimes(1);

    service.setPreference('dark');
    TestBed.tick();
    expect(mql.removeEventListener).toHaveBeenCalledTimes(1);

    service.setPreference('system');
    TestBed.tick();
    expect(mql.addEventListener).toHaveBeenCalledTimes(2);

    TestBed.resetTestingModule();
    expect(mql.removeEventListener).toHaveBeenCalledTimes(2);
  });

  it('syncs the preference from a storage event of another tab and removes that listener on destroy', () => {
    stubMatchMedia(false);
    const add = vi.spyOn(window, 'addEventListener');
    const remove = vi.spyOn(window, 'removeEventListener');
    const service = create();
    window.localStorage.setItem(THEME_STORAGE_KEY, 'dark');
    window.dispatchEvent(new StorageEvent('storage', { key: THEME_STORAGE_KEY }));
    TestBed.tick();
    expect(service.preference()).toBe('dark');
    expect(root().getAttribute('data-theme')).toBe('dark');

    window.dispatchEvent(new StorageEvent('storage', { key: 'other' }));
    window.localStorage.removeItem(THEME_STORAGE_KEY);
    expect(service.preference()).toBe('dark'); // unrelated key is ignored

    expect(add).toHaveBeenCalledWith('storage', expect.any(Function));
    TestBed.resetTestingModule();
    expect(remove).toHaveBeenCalledWith('storage', expect.any(Function));
  });

  it('themeLabel returns the Turkish labels', () => {
    expect(themeLabel('light')).toBe('Açık');
    expect(themeLabel('dark')).toBe('Koyu');
    expect(themeLabel('system')).toBe('Sistem');
  });
});
