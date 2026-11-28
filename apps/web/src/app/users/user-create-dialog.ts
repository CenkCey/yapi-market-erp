import { Component, computed, inject, output, signal } from '@angular/core';
import { ApiClient, Role, UserDetail } from '@yapi/shared-client';
import { PasswordFieldComponent } from '../account/password-field';
import { ModalDirective } from '../stock/modal.directive';
import { RolePickerComponent } from './role-picker';
import { USER_NAME_RE, UserFailure, describeUserFailure, userFieldError } from './user-common';

/** Create dialog (W16 5). The password lives in one signal, is cleared on close and success, and is never logged or put in a URL. */
@Component({ selector: 'app-user-create-dialog', imports: [ModalDirective, PasswordFieldComponent, RolePickerComponent], templateUrl: './user-create-dialog.html' })
export class UserCreateDialogComponent {
  private readonly api = inject(ApiClient);
  readonly created = output<UserDetail>();
  readonly closed = output<string | null>();

  protected readonly userName = signal('');
  protected readonly displayName = signal('');
  protected readonly roles = signal<string[]>([]);
  protected readonly password = signal('');
  protected readonly submitting = signal(false);
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly failure = signal<UserFailure | null>(null);
  protected readonly rejections = signal<string[]>([]);
  protected readonly retryAfterNetwork = signal(false);
  protected readonly confirmDiscard = signal(false);
  protected readonly forbidden = signal(false);

  protected readonly dirty = computed(() => !!(this.userName() || this.displayName().trim() || this.roles().length || this.password()));
  protected readonly preview = computed(() => {
    const raw = this.userName().trim();
    return raw && raw !== raw.toLowerCase() && USER_NAME_RE.test(raw) ? raw.toLowerCase() : null;
  });

  hasUnsaved(): boolean {
    return this.dirty() && !this.submitting();
  }

  protected requestClose(): void {
    if (this.submitting()) return;
    if (this.dirty()) this.confirmDiscard.set(true);
    else this.close(null);
  }

  protected close(searchFor: string | null): void {
    this.password.set('');
    this.confirmDiscard.set(false);
    this.closed.emit(searchFor);
  }

  protected edited(field: string): void {
    this.errors.update((e) => ({ ...e, [field]: '' }));
    if (field === 'password') this.rejections.set([]);
    this.failure.set(null);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting() || this.forbidden()) return;
    this.failure.set(null);
    this.rejections.set([]);
    const errors: Record<string, string> = {};
    const name = this.userName().trim();
    const display = this.displayName().trim();
    if (!name) errors['userName'] = 'Kullanıcı adını yazın.';
    else if (!USER_NAME_RE.test(name)) errors['userName'] = 'Yalnızca harf, rakam, nokta, tire ve alt çizgi kullanın. Türkçe karakter ve boşluk olmaz.';
    if (!display) errors['displayName'] = 'Görünen adı yazın.';
    if (this.roles().length === 0) errors['roles'] = 'En az bir rol seçin.';
    if (!this.password()) errors['password'] = 'İlk şifreyi yazın.';
    this.errors.set(errors);
    const first = ['userName', 'displayName', 'roles', 'password'].find((k) => errors[k]);
    if (first) return this.focus(first);
    this.submitting.set(true);
    try {
      const r = await this.api.createUser({ userName: name, displayName: display, roles: this.roles() as Role[], initialPassword: this.password() });
      this.password.set('');
      this.created.emit(r.value);
    } catch (error) {
      this.onFailure(describeUserFailure(error, 'create'));
    } finally {
      this.submitting.set(false);
    }
  }

  private onFailure(f: UserFailure): void {
    switch (f.kind) {
      case 'duplicate':
        this.errors.set({ userName: 'Bu kullanıcı adı zaten kullanılıyor.' });
        return this.focus('userName');
      case 'passwordRejected':
        this.rejections.set(f.reasons);
        return this.focus('password');
      case 'validation': {
        const e: Record<string, string> = {};
        for (const k of ['userName', 'displayName', 'roles', 'initialPassword']) {
          if (userFieldError(f.fieldErrors, k)) e[k === 'initialPassword' ? 'password' : k] = k === 'roles' ? 'En az bir rol seçin.' : 'Geçerli bir değer girin.';
        }
        this.errors.set(e);
        if (Object.keys(e).length) return this.focus(Object.keys(e)[0]);
        break;
      }
      case 'forbidden':
        this.forbidden.set(true);
        break;
      case 'network':
        this.retryAfterNetwork.set(true);
        break;
    }
    this.failure.set(f);
  }

  protected duplicateSuffix(): boolean {
    return !!this.errors()['userName'] && this.retryAfterNetwork();
  }

  private focus(field: string): void {
    setTimeout(() => document.getElementById(field === 'roles' ? 'uc-roles-Manager' : 'uc-' + field)?.focus());
  }
}
