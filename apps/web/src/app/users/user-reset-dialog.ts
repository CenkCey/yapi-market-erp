import { Component, computed, inject, input, output, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiClient, UserDetail, Versioned } from '@yapi/shared-client';
import { PasswordFieldComponent } from '../account/password-field';
import { ModalDirective } from '../stock/modal.directive';
import { UserFailure, describeUserFailure } from './user-common';

/** Reset-password dialog (W16 6.3). The typed password is cleared on every close and on success; it is never logged or stored elsewhere. */
@Component({ selector: 'app-user-reset-dialog', imports: [ModalDirective, PasswordFieldComponent, RouterLink], templateUrl: './user-reset-dialog.html' })
export class UserResetDialogComponent {
  private readonly api = inject(ApiClient);
  readonly user = input.required<UserDetail>();
  /** Emits the fresh user with its ETag. */
  readonly done = output<Versioned<UserDetail>>();
  readonly closed = output<void>();

  protected readonly password = signal('');
  protected readonly submitting = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly rejections = signal<string[]>([]);
  protected readonly failure = signal<UserFailure | null>(null);
  protected readonly confirmDiscard = signal(false);
  protected readonly dirty = computed(() => this.password() !== '');

  protected requestClose(): void {
    if (this.submitting()) return;
    if (this.dirty()) this.confirmDiscard.set(true);
    else this.close();
  }

  protected close(): void {
    this.password.set('');
    this.confirmDiscard.set(false);
    this.closed.emit();
  }

  protected edited(): void {
    this.error.set(null);
    this.rejections.set([]);
    this.failure.set(null);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting()) return;
    this.edited();
    if (!this.password()) {
      this.error.set('Yeni şifreyi yazın.');
      setTimeout(() => document.getElementById('ur-password')?.focus());
      return;
    }
    this.submitting.set(true);
    try {
      const r = await this.api.resetUserPassword(this.user().userId, this.password());
      this.password.set('');
      this.done.emit(r);
    } catch (error) {
      const f = describeUserFailure(error, 'repeatable');
      if (f.kind === 'passwordRejected') {
        this.rejections.set(f.reasons);
        setTimeout(() => document.getElementById('ur-password')?.focus());
      } else if (f.kind === 'validation' && Object.keys(f.fieldErrors).some((k) => k.toLowerCase().endsWith('userid'))) {
        this.failure.set({ ...f, message: 'Kendi şifrenizi buradan sıfırlayamazsınız. Şifremi değiştir sayfasını kullanın.' });
      } else {
        this.failure.set(f);
      }
    } finally {
      this.submitting.set(false);
    }
  }
}
