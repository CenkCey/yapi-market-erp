import { Component, ElementRef, inject, signal, viewChild } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { ApiError, PlatformApi } from '../core/api';
import { waitText } from '../core/format';
import { passwordReason } from '../core/messages';
import { Session } from '../core/session';

@Component({
  selector: 'app-password',
  imports: [RouterLink],
  templateUrl: './password.html',
})
export class PasswordComponent {
  private readonly api = inject(PlatformApi);
  protected readonly session = inject(Session);
  private readonly router = inject(Router);

  protected readonly current = signal('');
  protected readonly next = signal('');
  protected readonly again = signal('');
  protected readonly show = signal(false);
  protected readonly busy = signal(false);
  protected readonly currentError = signal('');
  protected readonly nextErrors = signal<string[]>([]);
  protected readonly againError = signal('');
  protected readonly alert = signal<{ kind: 'error' | 'warn' | 'info' | 'success'; text: string; trace?: string | null } | null>(null);
  private readonly currentInput = viewChild<ElementRef<HTMLInputElement>>('currentInput');
  private readonly nextInput = viewChild<ElementRef<HTMLInputElement>>('nextInput');
  private readonly againInput = viewChild<ElementRef<HTMLInputElement>>('againInput');

  protected get forced(): boolean {
    return this.session.user()?.mustChangePassword === true;
  }

  protected async submit(): Promise<void> {
    if (this.busy()) return;
    this.alert.set(null);
    this.currentError.set(this.current() ? '' : 'Mevcut şifre gerekli.');
    this.nextErrors.set(this.next() ? [] : ['Yeni şifre gerekli.']);
    this.againError.set(this.next() !== this.again() ? 'Şifreler aynı değil.' : '');
    if (this.currentError()) return void this.currentInput()?.nativeElement.focus();
    if (this.nextErrors().length) return void this.nextInput()?.nativeElement.focus();
    if (this.againError()) return void this.againInput()?.nativeElement.focus();
    this.busy.set(true);
    try {
      await this.api.changeOwnPassword(this.current(), this.next());
      this.clear();
      if (this.forced) {
        await this.session.refreshUser();
        await this.router.navigateByUrl('/talepler');
      } else {
        this.alert.set({ kind: 'success', text: 'Şifreniz değiştirildi. Diğer oturumlarınız kapatıldı.' });
      }
    } catch (e) {
      this.clear();
      this.fail(e);
    } finally {
      this.busy.set(false);
    }
  }

  private clear(): void {
    this.current.set('');
    this.next.set('');
    this.again.set('');
  }

  private fail(e: unknown): void {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 400 && e.code === 'PASSWORD_REJECTED') {
      this.nextErrors.set(e.reasons.length ? e.reasons.map(passwordReason) : ['Şifre politikasına uymuyor.']);
      queueMicrotask(() => this.nextInput()?.nativeElement.focus());
    } else if (e.status === 400 && e.fieldErrors['currentPassword']) {
      this.currentError.set('Mevcut şifre hatalı.');
      queueMicrotask(() => this.currentInput()?.nativeElement.focus());
    } else if (e.status === 409) {
      this.alert.set({ kind: 'warn', text: 'Hesap bilgileriniz bu sırada değişti. Sayfayı yenileyip tekrar deneyin.' });
    } else if (e.status === 429) {
      this.alert.set({ kind: 'info', text: `Çok fazla deneme. ${waitText(e.retryAfter)} sonra tekrar deneyin.` });
    } else if (e.status !== 401) {
      // 401 is handled by the session hook (redirect to login with the expired notice).
      this.alert.set({ kind: 'error', text: 'Şifre değiştirilemedi. Biraz sonra tekrar deneyin.', trace: e.traceId });
    }
  }
}
