import { Component, inject } from '@angular/core';
import { ThemePref, ThemeService } from '../core/theme.service';
import { IconComponent } from './icon';

const OPTIONS: readonly { value: ThemePref; label: string }[] = [
  { value: 'system', label: 'Sistem' },
  { value: 'light', label: 'Açık' },
  { value: 'dark', label: 'Koyu' },
];

/** Segmented Sistem / Açık / Koyu control with radio semantics; selection shown by check icon, bold text and border, not colour alone. */
@Component({
  selector: 'app-theme-picker',
  imports: [IconComponent],
  template: `
    <span class="lbl s13" id="theme-lbl">Görünüm</span>
    <div class="seg" role="radiogroup" aria-labelledby="theme-lbl" (keydown)="key($event)">
      @for (o of options; track o.value) {
        @let on = theme.pref() === o.value;
        <button type="button" role="radio" [attr.aria-checked]="on" [attr.tabindex]="on ? 0 : -1" [class.on]="on" (click)="theme.set(o.value)">
          @if (on) {<svg icon="check"></svg>}{{ o.label }}
        </button>
      }
    </div>
  `,
})
export class ThemePickerComponent {
  protected readonly theme = inject(ThemeService);
  protected readonly options = OPTIONS;

  /** Radio-group arrow keys: move and select. */
  protected key(e: KeyboardEvent): void {
    const step = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[e.key];
    if (!step) return;
    e.preventDefault();
    const i = (OPTIONS.findIndex((o) => o.value === this.theme.pref()) + step + OPTIONS.length) % OPTIONS.length;
    this.theme.set(OPTIONS[i].value);
    ((e.currentTarget as HTMLElement).querySelectorAll('button')[i] as HTMLElement | undefined)?.focus();
  }
}
