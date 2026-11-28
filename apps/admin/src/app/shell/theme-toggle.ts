import { Component, inject } from '@angular/core';
import { THEME_LABEL, ThemeService } from '../core/theme';

@Component({
  selector: 'app-theme-toggle',
  template: `<button type="button" class="icon-btn" [attr.aria-label]="'Tema: ' + label()" [attr.title]="'Tema: ' + label() + ' (değiştirmek için tıklayın)'" (click)="theme.cycle()">
    <svg aria-hidden="true" viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round">
      @switch (theme.preference()) {
        @case ('light') { <circle cx="12" cy="12" r="4" /><path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4" /> }
        @case ('dark') { <path d="M20 14.5A8 8 0 019.5 4 8 8 0 1020 14.5z" /> }
        @default { <rect x="3" y="4" width="18" height="12" rx="2" /><path d="M8 20h8M12 16v4" /> }
      }
    </svg>
    <span class="icon-label">{{ label() }}</span>
  </button>`,
})
export class ThemeToggleComponent {
  protected readonly theme = inject(ThemeService);
  protected label = () => THEME_LABEL[this.theme.preference()];
}
