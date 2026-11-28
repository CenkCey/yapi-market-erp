import { DestroyRef, Injectable, computed, effect, inject, signal } from '@angular/core';

export type ThemePreference = 'system' | 'light' | 'dark';
export type ResolvedTheme = 'light' | 'dark';

/** localStorage key; stores only `light` or `dark` (a missing key means "system"). */
export const THEME_STORAGE_KEY = 'ym-theme';

export const THEME_OPTIONS: ReadonlyArray<{ value: ThemePreference; label: string }> = [
  { value: 'light', label: 'Açık' },
  { value: 'dark', label: 'Koyu' },
  { value: 'system', label: 'Sistem' },
];

export function themeLabel(preference: ThemePreference): string {
  return THEME_OPTIONS.find((o) => o.value === preference)?.label ?? 'Sistem';
}

function readStoredPreference(): ThemePreference {
  try {
    const value = window.localStorage.getItem(THEME_STORAGE_KEY);
    return value === 'light' || value === 'dark' ? value : 'system';
  } catch {
    return 'system'; // storage blocked or throwing: behave as "system"
  }
}

function writeStoredPreference(preference: ThemePreference): void {
  try {
    if (preference === 'system') window.localStorage.removeItem(THEME_STORAGE_KEY);
    else window.localStorage.setItem(THEME_STORAGE_KEY, preference);
  } catch {
    // The preference still applies for this session.
  }
}

/**
 * Light / dark / system theme. The resolved theme is written to `<html data-theme>` and `color-scheme`; the inline
 * script in index.html does the same before first paint so there is no flash.
 */
@Injectable({ providedIn: 'root' })
export class ThemeService {
  readonly preference = signal<ThemePreference>(readStoredPreference());

  private readonly mediaQuery: MediaQueryList | null =
    typeof window !== 'undefined' && typeof window.matchMedia === 'function'
      ? window.matchMedia('(prefers-color-scheme: dark)')
      : null; // jsdom and very old browsers have no matchMedia
  private readonly systemDark = signal(this.mediaQuery?.matches ?? false);

  readonly resolved = computed<ResolvedTheme>(() =>
    this.preference() === 'system' ? (this.systemDark() ? 'dark' : 'light') : (this.preference() as ResolvedTheme),
  );

  constructor() {
    // Apply the resolved theme to the document.
    effect(() => {
      const theme = this.resolved();
      document.documentElement.setAttribute('data-theme', theme);
      document.documentElement.style.colorScheme = theme;
    });

    // Follow the operating system only while the preference is "system".
    effect((onCleanup) => {
      const mql = this.mediaQuery;
      if (!mql || this.preference() !== 'system') return;
      this.systemDark.set(mql.matches);
      const listener = (event: MediaQueryListEvent) => this.systemDark.set(event.matches);
      mql.addEventListener('change', listener);
      onCleanup(() => mql.removeEventListener('change', listener));
    });

    // Keep other tabs in sync.
    const onStorage = (event: StorageEvent) => {
      if (event.key === null || event.key === THEME_STORAGE_KEY) this.preference.set(readStoredPreference());
    };
    window.addEventListener('storage', onStorage);
    inject(DestroyRef).onDestroy(() => window.removeEventListener('storage', onStorage));
  }

  setPreference(preference: ThemePreference): void {
    this.preference.set(preference);
    writeStoredPreference(preference);
  }
}
