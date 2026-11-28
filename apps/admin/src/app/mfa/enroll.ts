import { Component, ElementRef, OnDestroy, computed, inject, signal, viewChild } from '@angular/core';
import { Router } from '@angular/router';
import { ApiError, PlatformApi } from '../core/api';
import { waitText } from '../core/format';
import { Session } from '../core/session';
import type { MfaEnrollment } from '../core/types';

type Alert = { kind: 'error' | 'warn' | 'info' | 'success'; text: string; trace?: string | null };

/** Secrets (enrollment, recovery codes) live in these signals only: never stored, logged or put in the URL. */
@Component({
  selector: 'app-mfa-enroll',
  templateUrl: './enroll.html',
})
export class MfaEnrollComponent implements OnDestroy {
  private readonly api = inject(PlatformApi);
  private readonly router = inject(Router);
  protected readonly session = inject(Session);

  protected readonly password = signal('');
  protected readonly code = signal('');
  protected readonly enrollment = signal<MfaEnrollment | null>(null);
  protected readonly recoveryCodes = signal<string[] | null>(null);
  protected readonly saved = signal(false);
  protected readonly copied = signal('');
  protected readonly busy = signal(false);
  protected readonly fieldError = signal('');
  protected readonly alert = signal<Alert | null>(null);
  protected readonly step = computed(() => (this.recoveryCodes() ? 'C' : this.enrollment() ? 'B' : 'A'));
  protected readonly keyGroups = computed(() => this.enrollment()?.manualKey.replace(/\s/g, '').match(/.{1,4}/g)?.join(' ') ?? '');
  private readonly field = viewChild<ElementRef<HTMLInputElement>>('field');
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');

  ngOnDestroy(): void {
    this.recoveryCodes.set(null);
    this.enrollment.set(null);
    this.code.set('');
    this.password.set('');
  }

  protected async start(): Promise<void> {
    if (this.busy()) return;
    this.alert.set(null);
    this.fieldError.set(this.password() ? '' : 'Mevcut şifre gerekli.');
    if (this.fieldError()) return void this.field()?.nativeElement.focus();
    this.busy.set(true);
    try {
      this.enrollment.set(await this.api.startMfaEnrollment(this.password()));
      this.password.set('');
      queueMicrotask(() => this.field()?.nativeElement.focus());
    } catch (e) {
      this.password.set('');
      if (e instanceof ApiError && e.status === 400 && e.fieldErrors['currentPassword']) {
        this.fieldError.set('Mevcut şifre hatalı. Hatalı denemeler hesabı kilitleyebilir (5 deneme).');
        queueMicrotask(() => this.field()?.nativeElement.focus());
      } else this.fail(e);
    } finally {
      this.busy.set(false);
    }
  }

  protected async confirm(): Promise<void> {
    if (this.busy()) return;
    this.alert.set(null);
    const ok = /^[0-9]{6}$/.test(this.code().trim()); // local precheck only
    this.fieldError.set(ok ? '' : '6 haneli kodu girin.');
    if (!ok) return void this.field()?.nativeElement.focus();
    this.busy.set(true);
    try {
      this.recoveryCodes.set(await this.api.confirmMfaEnrollment(this.code().trim()));
      this.enrollment.set(null);
      this.code.set('');
      queueMicrotask(() => this.heading()?.nativeElement.focus());
      await this.session.refreshUser();
    } catch (e) {
      this.code.set('');
      if (e instanceof ApiError && e.code === 'INVALID_MFA_CODE') {
        this.fieldError.set('Kod hatalı. Uygulamadaki güncel kodu girin.');
        queueMicrotask(() => this.field()?.nativeElement.focus());
      } else this.fail(e);
    } finally {
      this.busy.set(false);
    }
  }

  protected async copy(text: string, what: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      this.copied.set(what);
    } catch {
      this.copied.set('');
      this.alert.set({ kind: 'warn', text: 'Kopyalanamadı. Metni seçip elle kopyalayın.' });
    }
  }

  protected async finish(): Promise<void> {
    if (!this.saved()) return;
    this.recoveryCodes.set(null);
    await this.router.navigateByUrl('/talepler');
  }

  protected restart(): void {
    this.enrollment.set(null);
    this.code.set('');
    this.fieldError.set('');
    this.alert.set(null);
  }

  private fail(e: unknown): void {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 429) this.alert.set({ kind: 'info', text: `Çok fazla deneme. ${waitText(e.retryAfter)} sonra tekrar deneyin.` });
    else if (e.code === 'MFA_ALREADY_ENABLED') this.alert.set({ kind: 'info', text: 'İki adımlı doğrulama zaten açık.' });
    else if (e.code === 'MFA_ENROLLMENT_NOT_STARTED') {
      this.restart();
      this.alert.set({ kind: 'warn', text: 'Kurulum süresi doldu. Şifrenizle yeniden başlayın.' });
    } else if (e.status !== 401) this.alert.set({ kind: 'error', text: 'İşlem tamamlanamadı. Biraz sonra tekrar deneyin.', trace: e.traceId });
  }
}
