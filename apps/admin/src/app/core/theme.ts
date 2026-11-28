import { Injectable, signal } from '@angular/core';

export type ThemePreference = 'system' | 'light' | 'dark';
export const THEME_KEY = 'ymadmin-theme';
export const THEME_ORDER: readonly ThemePreference[] = ['system', 'light', 'dark'];
export const THEME_LABEL: Record<ThemePreference, string> = { system: 'Sistem', light: 'Açık', dark: 'Koyu' };

function read(): ThemePreference {
  try {
    const v = localStorage.getItem(THEME_KEY);
    return v === 'light' || v === 'dark' ? v : 'system';
  } catch {
    return 'system'; // storage blocked: in-memory only
  }
}

/** System / Light / Dark. Only `light` or `dark` is stored (absent = system). Matches the pre-paint script in index.html. */
@Injectable({ providedIn: 'root' })
export class ThemeService {
  readonly preference = signal<ThemePreference>(read());
  private readonly mq = typeof matchMedia === 'function' ? matchMedia('(prefers-color-scheme: dark)') : null;

  constructor() {
    this.apply();
    this.mq?.addEventListener('change', () => this.apply());
  }

  cycle(): void {
    const next = THEME_ORDER[(THEME_ORDER.indexOf(this.preference()) + 1) % THEME_ORDER.length];
    this.preference.set(next);
    try {
      if (next === 'system') localStorage.removeItem(THEME_KEY);
      else localStorage.setItem(THEME_KEY, next);
    } catch {
      // keeps working for this session
    }
    this.apply();
  }

  private apply(): void {
    const p = this.preference();
    const dark = p === 'dark' || (p === 'system' && !!this.mq?.matches);
    document.documentElement.setAttribute('data-theme', dark ? 'dark' : 'light');
  }
}
