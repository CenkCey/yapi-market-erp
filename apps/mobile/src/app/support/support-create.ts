import { Component, computed, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { IonContent } from '@ionic/angular';
import { ApiClient, ApiError, NetworkError, SupportCategory, SupportPriority } from '@yapi/shared-client';
import { ConnectivityService } from '../core/connectivity';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';
import { APP_VERSION, CATEGORIES, PRIORITIES, retryMinutes, reveal, supportFailure } from './support';

/** Route TEMPLATE sent as technical context, never the concrete URL. */
const ROUTE = '/destek/yeni';
const TITLE_MAX = 120;
const BODY_MAX = 4000;

/**
 * P6 create. No Idempotency-Key exists, so: a synchronous busy flag blocks a double tap, and after a network error or timeout
 * nothing is resent automatically; the user is told it may exist and the button wakes only after an edit.
 */
@Component({
  selector: 'app-support-create',
  imports: [RouterLink, IonContent, IconComponent],
  host: { class: 'pg kpg' },
  template: `
    <header class="hdr">
      <a class="bk" routerLink="/destek" aria-label="Vazgeç, Destek listesine dön"><svg icon="back"></svg><span>Vazgeç</span></a>
      <h1>Yeni talep</h1>
    </header>
    <ion-content>
      <main class="screen">
        <p class="banner banner-info"><svg icon="info"></svg><span>Şifre, müşteri veya iş bilgisi yazmayın. Yalnızca sorunu anlatın.</span></p>
        @if (notice(); as n) {
          <p [class]="'banner ' + n.cls" [attr.role]="n.cls === 'banner-error' ? 'alert' : 'status'"><svg [icon]="n.cls === 'banner-info' ? 'info' : 'warn'"></svg><span>{{ n.text }}</span></p>
          @if (n.list) { <a class="txtbtn" routerLink="/destek">Listeyi aç</a> }
        }
        <div role="radiogroup" aria-labelledby="cat-lbl">
          <p class="lbl" id="cat-lbl">Konu türü</p>
          <div class="opt2">
            @for (c of categories; track c.value) {
              <button type="button" class="opt" role="radio" [attr.aria-checked]="category() === c.value" [attr.aria-pressed]="category() === c.value" [disabled]="busy()" (click)="setCategory(c.value)">
                <span class="ck">@if (category() === c.value) {<svg icon="check"></svg>}</span>{{ c.label }}
              </button>
            }
          </div>
          @if (!category() && (title() || body())) { <p class="msg" role="alert"><svg icon="warn"></svg><span>Bir tür seçin.</span></p> }
          @if (fieldError('category'); as fe) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ fe }}</span></p> }
        </div>
        <div>
          <label class="lbl" for="s-title">Başlık</label>
          <input class="inp-text" id="s-title" maxlength="120" autocapitalize="sentences" enterkeyhint="next" [value]="title()" [disabled]="busy()"
            (input)="edit(title, $any($event.target).value)" (focus)="reveal($event)" [attr.aria-invalid]="fieldError('title') ? 'true' : null" aria-describedby="s-title-h" />
          <p id="s-title-h" class="s13 muted">Kısaca ne oldu?@if (title().length >= 100) { · {{ title().length }} / 120 }</p>
          @if (fieldError('title'); as fe) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ fe }}</span></p> }
        </div>
        <div>
          <label class="lbl" for="s-body">Açıklama</label>
          <textarea class="inp-text" id="s-body" maxlength="4000" autocapitalize="sentences" [value]="body()" [disabled]="busy()"
            (input)="edit(body, $any($event.target).value)" (focus)="reveal($event)" [attr.aria-invalid]="fieldError('body') ? 'true' : null" aria-describedby="s-body-h"></textarea>
          <p id="s-body-h" class="s13 muted">Ne yapmaya çalışıyordunuz, ne oldu? Hangi ürün (Ürün No) ile ilgili?@if (body().length >= 3600) { · {{ body().length }} / 4000 }</p>
          @if (fieldError('body'); as fe) { <p class="msg" role="alert"><svg icon="warn"></svg><span>{{ fe }}</span></p> }
        </div>
        <div>
          <p class="lbl" id="prio-lbl">Öncelik</p>
          <div class="seg" role="radiogroup" aria-labelledby="prio-lbl">
            @for (p of priorities; track p.value) {
              <button type="button" role="radio" [attr.aria-checked]="priority() === p.value" [class.on]="priority() === p.value" [disabled]="busy()" (click)="priority.set(p.value)">@if (priority() === p.value) {<svg icon="check"></svg>}{{ p.label }}</button>
            }
          </div>
          <p class="s13 muted">Yüksek: işiniz durdu veya veri yanlış görünüyor.</p>
        </div>
        <details>
          <summary class="txtbtn">Teknik bilgi eklenecek</summary>
          <dl class="dl card"><dt>Uygulama</dt><dd>mobil</dd><dt>Sürüm</dt><dd>{{ version }}</dd><dt>Sayfa</dt><dd class="mono">{{ route }}</dd></dl>
        </details>
      </main>
    </ion-content>
    <div class="foot">
      <button type="button" class="act" [disabled]="!canSend()" [attr.aria-disabled]="!canSend()" (click)="send()"><span>{{ busy() ? 'Gönderiliyor…' : 'Talebi gönder' }}</span><svg icon="arrow"></svg></button>
    </div>
  `,
})
export class SupportCreateComponent {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly session = inject(SessionService);
  protected readonly offline = inject(ConnectivityService).offline;
  protected readonly categories = CATEGORIES;
  protected readonly priorities = PRIORITIES;
  protected readonly version = APP_VERSION;
  protected readonly route = ROUTE;
  protected readonly reveal = reveal;
  protected readonly category = signal<SupportCategory | null>(null);
  protected readonly priority = signal<SupportPriority>('NORMAL');
  protected readonly title = signal('');
  protected readonly body = signal('');
  /** Set synchronously before the await: a second tap in the same tick sees it. */
  protected readonly busy = signal(false);
  /** Network error or timeout: the request may exist; sending stays off until the user edits something. */
  private readonly uncertain = signal(false);
  private readonly fields = signal<Record<string, string[]>>({});
  protected readonly notice = signal<{ cls: 'banner-info' | 'banner-error' | 'banner-warn'; text: string; list?: boolean } | null>(null);
  private lastTraceId: string | null = null;

  protected readonly valid = computed(() => {
    const t = this.title().trim().length;
    const b = this.body().trim().length;
    return this.category() !== null && t >= 1 && t <= TITLE_MAX && b >= 1 && b <= BODY_MAX;
  });
  protected readonly canSend = computed(() => this.valid() && !this.busy() && !this.offline() && !this.uncertain());

  protected fieldError(key: string): string | null {
    return this.fields()[key]?.[0] ?? this.fields()[key.charAt(0).toUpperCase() + key.slice(1)]?.[0] ?? null;
  }

  protected setCategory(c: SupportCategory): void {
    this.category.set(c);
    this.touched();
  }

  protected edit(target: { set(v: string): void }, value: string): void {
    target.set(value);
    this.touched();
  }

  private touched(): void {
    this.uncertain.set(false);
    this.fields.set({});
  }

  protected async send(): Promise<void> {
    if (this.busy() || !this.canSend()) return;
    this.busy.set(true);
    this.notice.set(null);
    try {
      const { value } = await this.api.createSupportRequest({
        category: this.category()!,
        priority: this.priority(),
        title: this.title().trim(),
        body: this.body().trim(),
        clientChannel: 'mobile',
        appVersion: APP_VERSION,
        route: ROUTE,
        ...(this.lastTraceId ? { lastTraceId: this.lastTraceId } : {}),
      });
      await this.router.navigate(['/destek', value.supportRequestId], { state: { created: true } });
    } catch (e) {
      const f = supportFailure(e);
      if (f.traceId) this.lastTraceId = f.traceId;
      if (e instanceof NetworkError) {
        this.uncertain.set(true);
        this.notice.set({ cls: 'banner-error', text: 'Gönderilemedi. Talebiniz oluşmuş olabilir; göndermeden önce Destek listesine bakın.', list: true });
      } else if (f.kind === 'rateLimited') {
        this.notice.set({ cls: 'banner-info', text: `Bir saat içinde çok fazla talep gönderdiniz. ${retryMinutes(e instanceof ApiError ? e.retryAfterSeconds : undefined)} dakika sonra tekrar deneyebilirsiniz.` });
      } else {
        if (f.kind === 'validation' && e instanceof ApiError) this.fields.set(e.fieldErrors);
        if (f.kind === 'unauthenticated') this.session.expire();
        this.notice.set({ cls: 'banner-error', text: f.message });
      }
    } finally {
      this.busy.set(false);
    }
  }
}
