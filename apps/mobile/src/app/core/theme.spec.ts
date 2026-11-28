import { TestBed } from '@angular/core/testing';
import { ThemePickerComponent } from '../shared/theme-picker';
import { THEME_KEY, ThemeService, applyTheme, readTheme } from './theme.service';

describe('theme', () => {
  afterEach(() => {
    localStorage.clear();
    document.documentElement.removeAttribute('data-theme');
    vi.restoreAllMocks();
  });

  it('readTheme defaults to system for missing, invalid or unreadable storage', () => {
    expect(readTheme()).toBe('system');
    localStorage.setItem(THEME_KEY, 'purple');
    expect(readTheme()).toBe('system');
    localStorage.setItem(THEME_KEY, 'dark');
    expect(readTheme()).toBe('dark');
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    expect(readTheme()).toBe('system');
  });

  it('applyTheme sets data-theme for light/dark and removes it for system', () => {
    const root = document.documentElement;
    applyTheme('dark');
    expect(root.getAttribute('data-theme')).toBe('dark');
    applyTheme('light');
    expect(root.getAttribute('data-theme')).toBe('light');
    applyTheme('system');
    expect(root.hasAttribute('data-theme')).toBe(false);
  });

  it('ThemeService.set persists, applies and survives a storage write failure', () => {
    const svc = TestBed.inject(ThemeService);
    expect(svc.pref()).toBe('system');
    svc.set('light');
    expect(localStorage.getItem(THEME_KEY)).toBe('light');
    expect(document.documentElement.getAttribute('data-theme')).toBe('light');
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('quota');
    });
    svc.set('dark');
    expect(svc.pref()).toBe('dark');
    expect(document.documentElement.getAttribute('data-theme')).toBe('dark');
  });

  it('picker: three radios, one aria-checked, click and arrow keys select', () => {
    const f = TestBed.createComponent(ThemePickerComponent);
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    const radios = () => [...el.querySelectorAll<HTMLButtonElement>('[role="radiogroup"] [role="radio"]')];
    expect(radios().map((r) => r.textContent?.trim())).toEqual(['Sistem', 'Açık', 'Koyu']);
    expect(radios().map((r) => r.getAttribute('aria-checked'))).toEqual(['true', 'false', 'false']);
    expect(radios()[0].querySelector('svg')).not.toBeNull(); // non-colour cue
    radios()[2].click();
    f.detectChanges();
    expect(radios().map((r) => r.getAttribute('aria-checked'))).toEqual(['false', 'false', 'true']);
    expect(radios().map((r) => r.tabIndex)).toEqual([-1, -1, 0]);
    expect(localStorage.getItem(THEME_KEY)).toBe('dark');
    el.querySelector('[role="radiogroup"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    f.detectChanges();
    expect(TestBed.inject(ThemeService).pref()).toBe('system');
    expect(document.documentElement.hasAttribute('data-theme')).toBe(false);
  });
});
