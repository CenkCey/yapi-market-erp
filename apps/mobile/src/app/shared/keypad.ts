import { Component, input, output } from '@angular/core';
import { IconComponent, IconName } from './icon';

/** One key press applied to the field text; the field stays the single source of truth (a signal in the screen). */
export function applyKey(value: string, key: string, fraction: boolean, maxLength: number): string {
  let next: string;
  if (key === 'B') next = value.slice(0, -1);
  else if (key === 'C') next = '';
  else if (key === ',') next = !fraction || value.includes(',') ? value : (value || '0') + ',';
  else if (/,\d{3}$/.test(value)) next = value; // at most 3 decimals, the quantity parser's limit
  else next = value === '0' ? key : value + key;
  return next.length > maxLength ? value : next;
}

/**
 * ADR-053 in-app keypad (direction A). Drives a real `<input inputmode="none">` owned by the screen through
 * `value` / `valueChange`; the keys never take focus from that input on touch. The bottom-left key is "C", or ","
 * only when the unit allows fractions. The optional action key is the screen's one primary action.
 */
@Component({
  selector: 'app-keypad',
  imports: [IconComponent],
  template: `
    <div class="kp" role="group" aria-label="Sayı tuşları">
      @for (k of digits; track k) {
        <button type="button" class="key" [disabled]="disabled()" (pointerdown)="$event.preventDefault()" (click)="press(k)">{{ k }}</button>
      }
      @if (fraction()) {
        <button type="button" class="key" aria-label="Ondalık virgül" [disabled]="disabled()" (pointerdown)="$event.preventDefault()" (click)="press(',')">,</button>
      } @else {
        <button type="button" class="key fn" aria-label="Temizle" [disabled]="disabled()" (pointerdown)="$event.preventDefault()" (click)="press('C')">C</button>
      }
      <button type="button" class="key" [disabled]="disabled()" (pointerdown)="$event.preventDefault()" (click)="press('0')">0</button>
      <button type="button" class="key fn" aria-label="Sil" [disabled]="disabled()" (pointerdown)="$event.preventDefault()" (click)="press('B')"><svg icon="bksp"></svg></button>
    </div>
    @if (actionLabel()) {
      <button type="button" class="act" [disabled]="actionDisabled()" (click)="action.emit()">
        <span>{{ actionLabel() }}</span>
        <span class="r">@if (actionValue()) {<b> {{ actionValue() }}</b>}<svg [icon]="actionIcon()"></svg></span>
      </button>
    }
  `,
  host: { class: 'keypad' },
})
export class KeypadComponent {
  readonly value = input('');
  readonly fraction = input(false);
  readonly maxLength = input(10);
  readonly disabled = input(false);
  readonly actionLabel = input('');
  readonly actionValue = input<string | null>(null);
  readonly actionDisabled = input(false);
  readonly actionIcon = input<IconName>('arrow');
  readonly valueChange = output<string>();
  readonly action = output<void>();
  protected readonly digits = ['1', '2', '3', '4', '5', '6', '7', '8', '9'];

  protected press(key: string): void {
    const next = applyKey(this.value(), key, this.fraction(), this.maxLength());
    if (next !== this.value()) this.valueChange.emit(next);
  }
}
