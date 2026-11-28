import { Component, OnDestroy, computed, input, model, output, signal } from '@angular/core';
import { passwordChecks } from '../core/password';

/** Password input with show/hide toggle, optional policy hints and server rejection list (W16 6.4). Value lives only in the parent's model. */
@Component({
  selector: 'app-password-field',
  templateUrl: './password-field.html',
})
export class PasswordFieldComponent implements OnDestroy {
  readonly fieldId = input.required<string>();
  readonly label = input.required<string>();
  readonly autocomplete = input<'new-password' | 'current-password'>('new-password');
  readonly userName = input<string | null>(null);
  readonly showHints = input(false);
  /** Field-level error (local or server). */
  readonly error = input<string | null>(null);
  /** PASSWORD_REJECTED list. */
  readonly rejections = input<string[]>([]);
  readonly helper = input<string | null>(null);
  readonly autofocus = input(false);
  readonly required = input(false);
  readonly value = model('');
  readonly edited = output();

  protected readonly show = signal(false);
  private readonly checkedValue = signal<string | null>(null);
  private timer: ReturnType<typeof setTimeout> | undefined;

  /** Live status of the two computable checks; refreshed on blur and 500 ms after typing stops (not per keystroke). */
  protected readonly checks = computed(() => {
    const v = this.checkedValue();
    return v === null || !this.showHints() ? null : passwordChecks(v, this.userName());
  });
  protected readonly describedBy = computed(() => [this.helper() ? this.fieldId() + '-help' : '', this.showHints() ? this.fieldId() + '-hints' : '', this.error() || this.rejections().length ? this.fieldId() + '-err' : ''].filter(Boolean).join(' ') || null);

  protected onInput(v: string): void {
    this.value.set(v);
    this.edited.emit();
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.checkedValue.set(this.value()), 500);
  }

  protected onBlur(): void {
    clearTimeout(this.timer);
    this.checkedValue.set(this.value());
  }

  ngOnDestroy(): void {
    clearTimeout(this.timer);
  }
}
