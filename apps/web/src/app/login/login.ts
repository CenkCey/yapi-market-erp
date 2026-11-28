import { Component, ElementRef, Injector, afterNextRender, inject, signal } from '@angular/core';
import { AbstractControl, FormBuilder, ReactiveFormsModule, ValidationErrors, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { describeFailure } from '../core/error-messages';
import { SessionService } from '../core/session.service';
import { ProductListContext } from '../products/list-query';

@Component({
  selector: 'app-login',
  imports: [ReactiveFormsModule],
  templateUrl: './login.html',
})
export class LoginComponent {
  private readonly fb = inject(FormBuilder);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  constructor() {
    // A signed-out screen starts a new session context: the previous user's list filters must not leak to the next user.
    inject(ProductListContext).params = {};
    // After logout (or any arrival) keyboard and screen-reader users land on the first field.
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLInputElement>('#userName')?.focus());
  }

  protected readonly form = this.fb.nonNullable.group({
    userName: ['', [requiredTrimmed, Validators.maxLength(100)]],
    password: ['', [Validators.required, Validators.maxLength(200)]],
  });
  protected readonly submitting = signal(false);
  protected readonly showPassword = signal(false);
  protected readonly errorMessage = signal<string | null>(null);
  protected readonly fieldErrors = signal<Record<string, string[]>>({});

  protected fieldError(name: string): string | null {
    const control = this.form.get(name);
    if (control?.touched && control.hasError('required')) {
      return name === 'userName' ? 'Kullanıcı adı gerekli.' : 'Şifre gerekli.';
    }
    return this.fieldErrors()[name]?.[0] ?? null;
  }

  /** UI state only: a stale server error is dropped as soon as the user edits a field. */
  protected clearFailure(): void {
    if (this.errorMessage() !== null) {
      this.errorMessage.set(null);
    }
    if (Object.keys(this.fieldErrors()).length > 0) {
      this.fieldErrors.set({});
    }
  }

  protected async submit(): Promise<void> {
    if (this.submitting()) {
      return;
    }
    this.form.markAllAsTouched();
    if (this.form.invalid) {
      // Move focus to the first invalid control (user name first).
      const id = this.form.controls.userName.invalid ? '#userName' : '#password';
      this.host.nativeElement.querySelector<HTMLInputElement>(id)?.focus();
      return;
    }
    this.submitting.set(true);
    this.errorMessage.set(null);
    this.fieldErrors.set({});
    const { userName, password } = this.form.getRawValue();
    let failed = false;
    try {
      await this.session.login(userName.trim(), password);
      this.form.reset();
      const target = this.safeReturnUrl();
      if (this.session.currentUser()?.mustChangePassword) await this.router.navigate(['/hesabim/sifre'], { queryParams: target === '/panel' ? {} : { returnUrl: target } });
      else await this.router.navigateByUrl(target);
    } catch (error) {
      failed = true;
      const failure = describeFailure(error);
      this.errorMessage.set(failure.message);
      this.fieldErrors.set(mapFieldErrors(failure.fieldErrors));
      this.form.controls.password.reset();
    } finally {
      this.submitting.set(false);
    }
    if (failed) {
      this.restoreFocusAfterFailure();
    }
  }

  /**
   * The submit button is disabled while the request runs, so a keyboard or pointer user who activated it can lose focus.
   * Once the form is enabled again, return focus to the field to retype (the password was cleared; user name on a field error).
   */
  private restoreFocusAfterFailure(): void {
    afterNextRender(
      () => {
        if (document.activeElement instanceof HTMLInputElement && this.host.nativeElement.contains(document.activeElement)) {
          return;
        }
        const id = this.fieldErrors()['userName'] ? '#userName' : '#password';
        this.host.nativeElement.querySelector<HTMLInputElement>(id)?.focus();
      },
      { injector: this.injector },
    );
  }

  /** Only same-app relative paths are honoured (no open redirect). */
  private safeReturnUrl(): string {
    const url = this.route.snapshot.queryParamMap.get('returnUrl');
    return url && url.startsWith('/') && !url.startsWith('//') && !url.startsWith('/giris') ? url : '/panel';
  }
}

/** `required` that also rejects whitespace-only input (the value is trimmed before it is sent). */
function requiredTrimmed(control: AbstractControl): ValidationErrors | null {
  return String(control.value ?? '').trim() ? null : { required: true };
}

/** Server member names may be PascalCase / camelCase; normalise to the form control names. */
function mapFieldErrors(errors: Record<string, string[]>): Record<string, string[]> {
  const mapped: Record<string, string[]> = {};
  for (const [key, messages] of Object.entries(errors)) {
    mapped[key.charAt(0).toLowerCase() + key.slice(1)] = messages;
  }
  return mapped;
}
