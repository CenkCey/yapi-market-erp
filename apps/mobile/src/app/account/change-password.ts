import { Component, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { IonContent, NavController } from '@ionic/angular';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { ConnectivityService } from '../core/connectivity';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';

const REASON_TEXT: Record<string, string> = {
  TooShort: 'En az 10 karakter olmalı.',
  TooLong: 'En fazla 128 karakter olabilir.',
  TooCommon: 'Bu şifre çok yaygın. Tahmin edilmesi zor bir şifre seçin.',
  ContainsUserName: 'Şifre kullanıcı adını içermemeli.',
  SameAsCurrent: 'Yeni şifre mevcut şifreyle aynı olamaz.',
};
const GENERIC_REJECTION = 'Şifre kurallara uymuyor. Daha uzun ve özgün bir şifre deneyin.';

/** Server `reasons[]` to Turkish lines; unknown or empty collapses into one generic line. */
export function rejectionTexts(e: ApiError): string[] {
  const known = [...new Set(e.passwordRejectionReasons)].filter((r) => r in REASON_TEXT).map((r) => REASON_TEXT[r]);
  return known.length ? known : [GENERIC_REJECTION];
}

/**
 * Change own password (ADR-052 amendment 2026-11-29). Forced (`mustChangePassword`): no back link, every other route redirects here.
 * Passwords live only in these signals, are never logged, and are cleared after every submit.
 */
@Component({
  selector: 'app-change-password',
  imports: [RouterLink, IonContent, IconComponent],
  host: { class: 'pg' },
  template: `
    <header class="hdr">
      @if (!forced()) { <a class="bk" routerLink="/ana" aria-label="Geri"><svg icon="back"></svg><span>Geri</span></a> }
      <h1>Şifre değiştir@if (forced()) {<span class="sub">Devam etmek için yeni bir şifre belirleyin.</span>}</h1>
    </header>
    <ion-content>
      <main class="screen">
        @if (error(); as e) { <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ e }}</span></p> }
        <form class="screen" style="padding: 0" (submit)="submit($event)" autocomplete="off" novalidate>
          <div>
            <label class="lbl" for="cp-current">Mevcut şifre</label>
            <input class="inp-text" id="cp-current" name="current" [type]="show() ? 'text' : 'password'" autocomplete="current-password" autocapitalize="none" autocorrect="off" spellcheck="false" enterkeyhint="next"
              [value]="current()" (input)="current.set($any($event.target).value)" [disabled]="busy()" [attr.aria-invalid]="fields()['current'] ? 'true' : null" />
            @if (fields()['current']; as m) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ m }}</span></p> }
          </div>
          <div>
            <label class="lbl" for="cp-next">Yeni şifre</label>
            <input class="inp-text" id="cp-next" name="next" [type]="show() ? 'text' : 'password'" autocomplete="new-password" autocapitalize="none" autocorrect="off" spellcheck="false" enterkeyhint="next"
              [value]="next()" (input)="next.set($any($event.target).value)" [disabled]="busy()" aria-describedby="cp-hint" [attr.aria-invalid]="fields()['next'] || rejections().length ? 'true' : null" />
            <p id="cp-hint" class="s13 muted">En az 10, en çok 128 karakter; kullanıcı adınızı içermemeli.</p>
            @if (fields()['next']; as m) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ m }}</span></p> }
            @for (r of rejections(); track r) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ r }}</span></p> }
          </div>
          <div>
            <label class="lbl" for="cp-repeat">Yeni şifre (tekrar)</label>
            <input class="inp-text" id="cp-repeat" name="repeat" [type]="show() ? 'text' : 'password'" autocomplete="new-password" autocapitalize="none" autocorrect="off" spellcheck="false" enterkeyhint="go"
              [value]="repeat()" (input)="repeat.set($any($event.target).value)" [disabled]="busy()" [attr.aria-invalid]="fields()['repeat'] ? 'true' : null" />
            @if (fields()['repeat']; as m) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ m }}</span></p> }
          </div>
          <button type="button" class="txtbtn" style="align-self: flex-start" [attr.aria-pressed]="show()" (click)="show.set(!show())"><svg [icon]="'eye'"></svg>{{ show() ? 'Şifreleri gizle' : 'Şifreleri göster' }}</button>
          <button type="submit" class="act" [disabled]="busy() || offline()" [attr.aria-disabled]="busy() || offline()"><span>{{ busy() ? 'Kaydediliyor…' : 'Şifreyi değiştir' }}</span><svg icon="check"></svg></button>
          @if (forced()) { <button type="button" class="btn2 danger" [disabled]="busy()" (click)="logout()">Çıkış yap</button> }
        </form>
      </main>
    </ion-content>
  `,
})
export class ChangePasswordComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly nav = inject(NavController);
  protected readonly offline = inject(ConnectivityService).offline;
  /** Fixed at entry: the flag flips to false on success while the page is still showing. */
  protected readonly forced = signal(!!this.session.currentUser()?.mustChangePassword);
  protected readonly current = signal('');
  protected readonly next = signal('');
  protected readonly repeat = signal('');
  protected readonly show = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly fields = signal<Record<string, string>>({});
  protected readonly rejections = signal<string[]>([]);

  protected logout(): Promise<void> {
    return this.session.logout();
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy() || this.offline()) return;
    this.error.set(null);
    this.rejections.set([]);
    const f: Record<string, string> = {};
    if (!this.current()) f['current'] = 'Mevcut şifreyi yazın.';
    if (!this.next()) f['next'] = 'Yeni şifreyi yazın.';
    if (!this.repeat()) f['repeat'] = 'Yeni şifreyi tekrar yazın.';
    else if (this.next() !== this.repeat()) f['repeat'] = 'Şifreler aynı değil.';
    this.fields.set(f);
    if (Object.keys(f).length) return;
    this.busy.set(true);
    try {
      await this.api.changeOwnPassword({ currentPassword: this.current(), newPassword: this.next() });
    } catch (e) {
      this.current.set('');
      this.next.set('');
      this.repeat.set('');
      this.fail(e);
      return;
    } finally {
      this.busy.set(false);
    }
    this.current.set('');
    this.next.set('');
    this.repeat.set('');
    try {
      await this.session.refresh();
    } catch {
      // The change succeeded but the user could not be reloaded: mustChangePassword would still send them back here
      // with a dead old password, so end the session; the next login uses the new password.
      return this.session.expire();
    }
    this.nav.setDirection('root', false);
    await this.router.navigate(['/ana']);
  }

  private fail(e: unknown): void {
    if (e instanceof NetworkError) return void this.error.set('Sunucuya ulaşılamadı. Şifre değişmemiş olabilir; tekrar deneyin.');
    if (e instanceof ApiError) {
      if (e.status === 401) return this.session.expire();
      if (e.code === 'PASSWORD_REJECTED') return void this.rejections.set(rejectionTexts(e));
      if (e.status === 400 || e.status === 422) {
        if (Object.keys(e.fieldErrors).some((k) => k.toLowerCase().endsWith('currentpassword'))) {
          return void this.fields.set({ current: 'Mevcut şifre yanlış ya da hesap geçici olarak kilitli. Biraz sonra tekrar deneyin.' });
        }
        return void this.error.set('Girilen bilgiler geçersiz. Alanları kontrol edin.');
      }
      if (e.status === 409) return void this.error.set('Hesabınız değişti (örneğin şifreniz sıfırlandı). Yeniden giriş yapın.');
      if (e.status === 429) return void this.error.set(e.retryAfterSeconds ? `Çok fazla deneme yapıldı. ${e.retryAfterSeconds} saniye sonra tekrar deneyin.` : 'Çok fazla deneme yapıldı. Biraz sonra tekrar deneyin.');
    }
    this.error.set('Beklenmeyen bir hata oluştu. Şifre değişmemiş olabilir; tekrar deneyin.');
  }
}
