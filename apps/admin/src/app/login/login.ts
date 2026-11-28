import { Component, ElementRef, inject, signal, viewChild } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiError, PlatformApi } from '../core/api';
import { safeReturn, waitText } from '../core/format';
import { Session } from '../core/session';

interface Notice {
  kind: 'error' | 'info';
  text: string;
  trace?: string | null;
  reload?: boolean;
}

@Component({
  selector: 'app-login',
  templateUrl: './login.html',
})
export class LoginComponent {
  private readonly session = inject(Session);
  private readonly api = inject(PlatformApi);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  protected readonly userName = signal('');
  protected readonly password = signal('');
  protected readonly showPassword = signal(false);
  protected readonly busy = signal(false);
  protected readonly userError = signal('');
  protected readonly passError = signal('');
  protected readonly notice = signal<Notice | null>(null);
  protected readonly step = signal<1 | 2>(1);
  protected readonly useRecovery = signal(false);
  protected readonly otp = signal('');
  protected readonly otpError = signal('');
  protected readonly info = signal<string | null>(this.initialInfo());
  private readonly userInput = viewChild<ElementRef<HTMLInputElement>>('userInput');
  private readonly passInput = viewChild<ElementRef<HTMLInputElement>>('passInput');
  private readonly otpInput = viewChild<ElementRef<HTMLInputElement>>('otpInput');
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');

  private initialInfo(): string | null {
    if (this.session.signedOut()) return 'Çıkış yapıldı.';
    if (this.session.expired()) return 'Oturumunuz sona erdi. Yeniden giriş yapın.';
    return null;
  }

  protected async submit(): Promise<void> {
    if (this.busy()) return; // synchronous in-flight guard
    this.notice.set(null);
    const u = this.userName();
    const p = this.password();
    this.userError.set(u ? '' : 'Kullanıcı adı gerekli.');
    this.passError.set(p ? '' : 'Şifre gerekli.');
    if (!u || !p) {
      (u ? this.passInput() : this.userInput())?.nativeElement.focus();
      return;
    }
    this.busy.set(true);
    try {
      await this.api.getCsrfToken();
      const r = await this.session.login(u, p);
      this.password.set('');
      if ('mfaRequired' in r) {
        this.info.set(null);
        this.step.set(2);
        queueMicrotask(() => this.otpInput()?.nativeElement.focus());
      } else {
        await this.done(r.mustChangePassword);
      }
    } catch (e) {
      this.password.set('');
      this.notice.set(this.map(e));
      queueMicrotask(() => this.passInput()?.nativeElement.focus());
    } finally {
      this.busy.set(false);
    }
  }

  private async done(mustChange: boolean): Promise<void> {
    const donus = safeReturn(this.route.snapshot.queryParamMap.get('donus'));
    await this.router.navigateByUrl(mustChange ? '/sifre' : (donus ?? '/talepler'));
  }

  protected async verify(): Promise<void> {
    if (this.busy()) return;
    this.notice.set(null);
    const v = this.otp().trim();
    const recovery = this.useRecovery();
    // Local precheck only: the server decides validity.
    const ok = recovery ? v.replace(/-/g, '').length >= 16 : /^[0-9]{6}$/.test(v);
    this.otpError.set(ok ? '' : recovery ? 'Kurtarma kodunu girin (16 karakter).' : '6 haneli kodu girin.');
    if (!ok) return void this.otpInput()?.nativeElement.focus();
    this.busy.set(true);
    try {
      const user = await this.session.verifyMfa(recovery ? { recoveryCode: v } : { code: v });
      this.otp.set('');
      await this.done(user.mustChangePassword);
    } catch (e) {
      this.otp.set('');
      if (e instanceof ApiError && e.code === 'MFA_CHALLENGE_INVALID') {
        this.back();
        this.notice.set({ kind: 'info', text: 'Doğrulama süresi doldu veya geçersiz. Şifrenizle yeniden giriş yapın.' });
      } else if (e instanceof ApiError && e.code === 'INVALID_MFA_CODE') {
        this.otpError.set(recovery ? 'Kurtarma kodu hatalı veya daha önce kullanılmış.' : 'Kod hatalı. Telefonunuzdaki güncel kodu girin.');
        queueMicrotask(() => this.otpInput()?.nativeElement.focus());
      } else {
        this.notice.set(this.map(e));
      }
    } finally {
      this.busy.set(false);
    }
  }

  protected back(): void {
    this.step.set(1);
    this.otp.set('');
    this.otpError.set('');
    this.useRecovery.set(false);
    queueMicrotask(() => this.heading()?.nativeElement.focus());
  }

  protected toggleRecovery(): void {
    this.useRecovery.set(!this.useRecovery());
    this.otp.set('');
    this.otpError.set('');
    queueMicrotask(() => this.otpInput()?.nativeElement.focus());
  }

  private map(e: unknown): Notice {
    if (!(e instanceof ApiError)) throw e;
    const trace = e.traceId;
    if (e.status === 401) {
      // Identical text for every credential failure: the server hides locked / unknown / deactivated.
      return { kind: 'error', text: 'Kullanıcı adı veya şifre hatalı. Art arda 5 hatalı denemede hesap 15 dakika kilitlenir.' };
    }
    if (e.status === 429) return { kind: 'info', text: `Çok fazla deneme. ${waitText(e.retryAfter)} sonra tekrar deneyin.` };
    if (e.code === 'CSRF_TOKEN_INVALID') return { kind: 'error', text: 'Güvenlik doğrulaması başarısız. Sayfayı yenileyin.', reload: true };
    if (e.status === 400 || e.status === 415) return { kind: 'error', text: 'İstek işlenemedi.', trace };
    return { kind: 'error', text: 'Şu an giriş yapılamıyor. Biraz sonra tekrar deneyin.', trace };
  }

  protected reload(): void {
    location.reload();
  }
}
