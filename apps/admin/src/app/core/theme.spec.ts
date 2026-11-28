import { TestBed } from '@angular/core/testing';
import { THEME_KEY, ThemeService } from './theme';

describe('ThemeService', () => {
  beforeEach(() => localStorage.removeItem(THEME_KEY));

  it('cycles system -> light -> dark -> system, storing only light or dark under ymadmin-theme', () => {
    const t = TestBed.inject(ThemeService);
    expect(t.preference()).toBe('system');
    t.cycle();
    expect([t.preference(), localStorage.getItem(THEME_KEY), document.documentElement.dataset['theme']]).toEqual(['light', 'light', 'light']);
    t.cycle();
    expect([t.preference(), localStorage.getItem(THEME_KEY), document.documentElement.dataset['theme']]).toEqual(['dark', 'dark', 'dark']);
    t.cycle();
    expect([t.preference(), localStorage.getItem(THEME_KEY)]).toEqual(['system', null]);
  });

  it('keeps working in memory when storage throws', () => {
    const t = TestBed.inject(ThemeService);
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked'); });
    expect(() => t.cycle()).not.toThrow();
    expect(t.preference()).toBe('light');
    vi.restoreAllMocks();
  });
});
