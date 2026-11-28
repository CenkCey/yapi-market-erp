import { Injectable, signal } from '@angular/core';

export type ThemePref = 'system' | 'light' | 'dark';
export const THEME_KEY = 'yapi.theme';

/** Stored choice; anything missing, invalid or unreadable (storage blocked) means 'system'. */
export function readTheme(): ThemePref {
  try {
    const v = localStorage.getItem(THEME_KEY);
    return v === 'light' || v === 'dark' ? v : 'system';
  } catch {
    return 'system';
  }
}

/** 'system' removes the attribute so the prefers-color-scheme rules in styles.scss apply. */
export function applyTheme(pref: ThemePref, root: HTMLElement = document.documentElement): void {
  if (pref === 'system') root.removeAttribute('data-theme');
  else root.setAttribute('data-theme', pref);
}

/** Light/dark choice (Sistem / Açık / Koyu). main.ts applies the stored value before bootstrap to avoid a flash. */
@Injectable({ providedIn: 'root' })
export class ThemeService {
  private readonly prefSignal = signal<ThemePref>(readTheme());
  readonly pref = this.prefSignal.asReadonly();

  set(pref: ThemePref): void {
    this.prefSignal.set(pref);
    applyTheme(pref);
    try {
      localStorage.setItem(THEME_KEY, pref);
    } catch {
      // Storage unavailable: the choice holds for this run only.
    }
  }
}
