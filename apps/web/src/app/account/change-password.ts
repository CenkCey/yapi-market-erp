import { NgTemplateOutlet } from '@angular/common';
import { Component, ElementRef, Injector, afterNextRender, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { isPasswordRejected, passwordRejectionTexts, safeReturnUrl } from '../core/password';
import { SessionService } from '../core/session.service';
import { PasswordFieldComponent } from './password-field';

export const FLASH_CHANGED = 'Şifreniz değiştirildi. Diğer cihazlardaki oturumlarınız kapatıldı.';
const WRONG_CURRENT = 'Mevcut şifre yanlış ya da hesap geçici olarak kilitli. Biraz sonra tekrar deneyin.';

/** `/hesabim/sifre`: forced presentation (login layout) while mustChangePassword, otherwise inside the shell (W16 8). Passwords live only in the three signals and are cleared on success. */
@Component({ selector: 'app-change-password', imports: [PasswordFieldComponent, NgTemplateOutlet], templateUrl: './change-password.html' })
export class ChangePasswordComponent {
  private readonly api = inject(ApiClient);
  protected readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  /** Fixed at entry: the flag flips to false on success while the page is still showing. */
  protected readonly forced = signal(!!this.session.currentUser()?.mustChangePassword);
  protected readonly userName = computed(() => this.session.currentUser()?.userName ?? null);

  protected readonly current = signal('');
  protected readonly next = signal('');
  protected readonly repeat = signal('');
  protected readonly submitting = signal(false);
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly rejections = signal<string[]>([]);
  protected readonly alert = signal<{ kind: 'warn' | 'error'; message: string; stale?: boolean } | null>(null);
  protected readonly flash = signal<string | null>(null);
  protected readonly wrongAttempts = signal(0);
  protected readonly afterNetwork = signal(false);
  private networkFailed = false;

  protected clearError(field: string): void {
    if (this.errors()[field]) this.errors.update((e) => ({ ...e, [field]: '' }));
    if (field === 'next') this.rejections.set([]);
    this.alert.set(null);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting()) return;
    this.flash.set(null);
    this.alert.set(null);
    const errors: Record<string, string> = {};
    if (!this.current()) errors['current'] = 'Mevcut şifreyi yazın.';
    if (!this.next()) errors['next'] = 'Yeni şifreyi yazın.';
    if (!this.repeat()) errors['repeat'] = 'Yeni şifreyi tekrar yazın.';
    else if (this.next() !== this.repeat()) errors['repeat'] = 'Şifreler aynı değil.';
    this.errors.set(errors);
    this.rejections.set([]);
    const first = ['current', 'next', 'repeat'].find((k) => errors[k]);
    if (first) return this.focus('cp-' + first);
    this.submitting.set(true);
    try {
      await this.api.changeOwnPassword({ currentPassword: this.current(), newPassword: this.next() });
    } catch (error) {
      this.fail(error);
      return;
    } finally {
      this.submitting.set(false);
    }
    this.current.set('');
    this.next.set('');
    this.repeat.set('');
    this.wrongAttempts.set(0);
    this.afterNetwork.set(false);
    this.networkFailed = false;
    if (!(await this.session.refresh())) this.session.clearMustChangePassword();
    if (this.forced()) {
      await this.router.navigateByUrl(safeReturnUrl(this.route.snapshot.queryParamMap.get('returnUrl')) ?? '/panel');
    } else {
      this.flash.set(FLASH_CHANGED);
      this.focus('cp-flash');
    }
  }

  private fail(error: unknown): void {
    if (error instanceof NetworkError) {
      this.networkFailed = true;
      this.alert.set({ kind: 'warn', message: 'Bağlantı koptu. Tekrar deneyin.' });
      return;
    }
    if (isPasswordRejected(error)) {
      this.rejections.set(passwordRejectionTexts(error));
      return this.focus('cp-next');
    }
    if (error instanceof ApiError) {
      if (error.code === 'VALIDATION_FAILED' && Object.keys(error.fieldErrors).some((k) => k.toLowerCase().endsWith('currentpassword'))) {
        this.errors.set({ current: WRONG_CURRENT });
        this.current.set('');
        this.wrongAttempts.update((n) => n + 1);
        this.afterNetwork.set(this.networkFailed);
        return this.focus('cp-current');
      }
      if (error.code === 'STALE_VERSION' || error.status === 409) {
        this.alert.set({ kind: 'warn', stale: true, message: 'Hesabınız değişti (örneğin şifreniz bir yönetici tarafından sıfırlandı). Lütfen yeniden giriş yapın.' });
        return;
      }
      if (error.status === 503) return void this.alert.set({ kind: 'error', message: 'Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.' });
      if (error.status === 401) return void this.alert.set({ kind: 'warn', message: 'Oturumunuz sona erdi. Lütfen yeniden giriş yapın.' }); // the fetch wrapper also redirects to /giris
    }
    this.alert.set({ kind: 'error', message: 'Beklenmeyen bir hata oluştu. Hiçbir şey kaydedilmedi; yeniden deneyin.' });
  }

  protected async toLogin(): Promise<void> {
    await this.session.logout();
  }

  protected back(): void {
    if (history.length > 1) history.back();
    else void this.router.navigate(['/panel']);
  }

  private focus(id: string): void {
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('#' + id)?.focus(), { injector: this.injector });
  }
}
