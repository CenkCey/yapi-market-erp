import { Component, DestroyRef, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { IonContent } from '@ionic/angular';
import { ApiClient, ApiError, NetworkError, SupportMessage, SupportRequestDetail } from '@yapi/shared-client';
import { ConnectivityService } from '../core/connectivity';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';
import { PagePoller } from './poll';
import { SupportFailure, categoryText, dayLabel, eventText, fullDate, hhmm, retryMinutes, reveal, statusSentence, statusText, statusTone, supportFailure, visibleEvents } from './support';

type Notice = { cls: 'banner-info' | 'banner-warn' | 'banner-error'; text: string };
type ThreadItem = { day: string } | { msg: SupportMessage };
const POLL_MS = 20_000;
const RESOLVED_POLL_MS = 5 * 60_000;
const BODY_MAX = 4000;

/**
 * P6 detail: status sentence, thread, composer (requester only) and close (requester or Support.ViewAll). The ETag is replaced by
 * EVERY response (get, reply 201, close), so a close right after a reply never sends a stale If-Match. Reply and close are never
 * resent automatically. Polling every 20 s (5 min when RESOLVED, none when CLOSED) only while the page is active.
 */
@Component({
  selector: 'app-support-detail',
  imports: [RouterLink, IonContent, IconComponent],
  host: { class: 'pg kpg' },
  template: `
    <header class="hdr">
      <a class="bk" routerLink="/destek" aria-label="Geri: Destek"><svg icon="back"></svg><span>Destek</span></a>
      <span class="spacer"></span>
      @if (req(); as r) {
        @if (r.status !== 'CLOSED') {
          <button type="button" id="close-open" class="hact danger" [disabled]="busy() || offline()" [attr.aria-disabled]="busy() || offline()" (click)="askClose()">Kapat</button>
        }
      }
    </header>
    <ion-content>
      <main class="screen" [attr.aria-busy]="loading()">
        <p class="sr" role="status" aria-live="polite">{{ live() }}</p>
        @if (notFound()) {
          <div class="empty" role="status">
            <p class="s24 b">Talep bulunamadı.</p>
            <p class="muted">Bağlantı hatalı olabilir ya da bu talebi görme yetkiniz yok.</p>
            <a class="btn2" routerLink="/destek">Taleplere dön</a>
          </div>
        } @else {
          @if (error(); as e) {
            <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ e.message }}</span></p>
            @if (e.traceId) { <p class="s13 muted">Kod: {{ e.traceId }}</p> }
            @if (e.kind !== 'forbidden' && e.kind !== 'unauthenticated') { <button type="button" class="btn2" (click)="load()"><svg icon="refresh"></svg>Tekrar dene</button> }
          }
          @if (notice(); as n) {
            <p [class]="'banner ' + n.cls" [attr.role]="n.cls === 'banner-error' ? 'alert' : 'status'"><svg [icon]="n.cls === 'banner-info' ? 'info' : 'warn'"></svg><span>{{ n.text }}</span></p>
          }
          @if (loading() && !req()) {
            <div role="status" aria-label="Talep yükleniyor" class="list"><span class="skel" style="height: 5rem"></span><span class="skel"></span><span class="skel"></span><span class="skel"></span></div>
          }
          @if (req(); as r) {
            @let tn = tone(r.status);
            <div>
              <h1 class="s24 b" style="overflow-wrap: anywhere">{{ r.title }}</h1>
              <p class="s13 muted">#{{ r.number }} · {{ cat(r.category) }} · <time [attr.datetime]="r.createdAt">{{ full(r.createdAt) }}</time>@if (!r.isOwn) { · {{ r.requesterDisplayName }} }</p>
            </div>
            <section class="card" style="display: flex; flex-direction: column; gap: 8px" aria-label="Durum">
              <span [class]="'st ' + tn[0]"><svg [icon]="tn[1]"></svg>{{ text(r.status, r.isOwn) }}</span>
              <p>{{ sentence(r.status, r.isOwn) }}</p>
              @if (r.status === 'CLOSED' && r.isOwn) { <a class="btn2" routerLink="/destek/yeni">Yeni talep</a> }
            </section>
            <ol class="thread" aria-label="Mesajlar">
              @for (it of thread(); track $index) {
                @if ($any(it).day; as d) {
                  <li class="day" aria-hidden="true">{{ d }}</li>
                } @else {
                  @let m = $any(it).msg;
                  <li [class]="'bub ' + (m.isOwn ? 'own' : m.authorRealm === 'PLATFORM' ? 'vendor' : 'peer')">
                    <span class="sr">{{ m.isOwn ? 'Siz' : m.authorDisplayName }}, {{ hm(m.createdAt) }}:</span>
                    @if (!m.isOwn) { <span class="who" aria-hidden="true">{{ m.authorDisplayName }}@if (m.authorRealm === 'PLATFORM') { <span class="web-tag">Destek</span> }</span> }
                    <span class="txt">{{ m.body }}</span>
                    <time class="s13 muted" aria-hidden="true" [attr.datetime]="m.createdAt">{{ hm(m.createdAt) }}</time>
                  </li>
                }
              }
            </ol>
            <span #end class="end"></span>
            @if (fresh()) { <button type="button" class="btn2" (click)="toEnd()">Yeni yanıt ↓</button> }
            @if (pollFailures() >= 3) { <p class="s13 muted" role="status">Güncellemeler alınamıyor, yeniden deneniyor.</p> }
            @if (events().length) {
              <details>
                <summary class="txtbtn">Geçmiş</summary>
                <ul class="list" style="padding-top: 8px">
                  @for (e of events(); track e.eventId) { <li class="s13 muted"><time [attr.datetime]="e.occurredAt">{{ full(e.occurredAt) }}</time> · {{ evText(e) }}</li> }
                </ul>
              </details>
            }
          }
        }
      </main>
    </ion-content>
    @if (req(); as r) {
      @if (closeAsk()) {
        <div class="foot" role="alertdialog" aria-labelledby="close-t" aria-describedby="close-d" (keydown.escape)="cancelClose()">
          <p class="s24 b" id="close-t">Talep kapatılsın mı?</p>
          <p class="s17" id="close-d">Kapatılan talep yeniden açılamaz ve yanıt yazılamaz.</p>
          <div class="row2">
            <button type="button" id="close-no" class="btn2" [disabled]="busy()" (click)="cancelClose()">Vazgeç</button>
            <button type="button" class="btn2 dangerfill" [disabled]="busy() || offline()" [attr.aria-disabled]="busy() || offline()" (click)="close()">Talebi kapat</button>
          </div>
        </div>
      } @else if (r.status !== 'CLOSED' && r.isOwn) {
        <div class="foot" role="group" aria-label="Yanıt yaz">
          <label class="sr" for="reply">Yanıtınız</label>
          <textarea #replyBox class="inp-text reply" id="reply" rows="1" enterkeyhint="send" autocapitalize="sentences" maxlength="4000" placeholder="Yanıtınız" [value]="draft()" [disabled]="busy()"
            (input)="draft.set($any($event.target).value)" (focus)="reveal($event)"></textarea>
          <button type="button" class="act" [disabled]="!canSend()" [attr.aria-disabled]="!canSend()" (click)="send()"><span>{{ busy() ? 'Gönderiliyor…' : 'Gönder' }}</span><svg icon="arrow"></svg></button>
        </div>
      } @else if (r.status === 'CLOSED' && draft().trim()) {
        <details class="foot"><summary class="txtbtn">Yazdığınız metin</summary><p class="s17" style="white-space: pre-wrap">{{ draft() }}</p></details>
      } @else if (!r.isOwn && r.status !== 'CLOSED') {
        <div class="foot"><p class="s13 muted">Bu talebe yalnızca talep sahibi yanıt yazabilir. Siz kapatabilirsiniz.</p></div>
      }
    }
  `,
})
export class SupportDetailComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  protected readonly offline = inject(ConnectivityService).offline;
  private id = '';
  /** Replaced by every response; never read from `req().etag` after a write. */
  private etag = '';
  private first = true;
  /** Bumped by every GET and every write: a GET that finished after a newer response is dropped (its ETag is older). */
  private seq = 0;
  /** A poll hit 403/404: polling stops for good. */
  private dead = false;
  private readonly end = viewChild<ElementRef<HTMLElement>>('end');
  private readonly replyBox = viewChild<ElementRef<HTMLTextAreaElement>>('replyBox');

  protected readonly req = signal<SupportRequestDetail | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<SupportFailure | null>(null);
  protected readonly notFound = signal(false);
  protected readonly notice = signal<Notice | null>(null);
  protected readonly busy = signal(false);
  protected readonly draft = signal('');
  protected readonly closeAsk = signal(false);
  protected readonly live = signal('');
  protected readonly fresh = signal(false);
  protected readonly pollFailures = signal(0);
  protected readonly cat = categoryText;
  protected readonly text = statusText;
  protected readonly tone = statusTone;
  protected readonly sentence = statusSentence;
  protected readonly full = fullDate;
  protected readonly hm = hhmm;
  protected readonly evText = eventText;
  protected readonly reveal = reveal;
  protected readonly events = computed(() => visibleEvents(this.req()?.events ?? []));
  protected readonly canSend = computed(() => {
    const n = this.draft().trim().length;
    return n >= 1 && n <= BODY_MAX && !this.busy() && !this.offline();
  });
  protected readonly thread = computed<ThreadItem[]>(() => {
    const out: ThreadItem[] = [];
    let last = '';
    for (const m of this.req()?.messages ?? []) {
      const d = dayLabel(m.createdAt);
      if (d !== last) out.push({ day: (last = d) });
      out.push({ msg: m });
    }
    return out;
  });
  private readonly poller = new PagePoller(
    () => this.poll(),
    () => {
      const s = this.req()?.status;
      return this.dead || s === 'CLOSED' ? null : s === 'RESOLVED' ? RESOLVED_POLL_MS : POLL_MS;
    },
  );

  constructor() {
    const created = inject(Router).getCurrentNavigation()?.extras.state?.['created'] === true;
    if (created) this.notice.set({ cls: 'banner-info', text: 'Talebiniz alındı. Destek ekibi yanıtladığında burada görürsünüz.' });
    inject(ActivatedRoute)
      .paramMap.pipe(takeUntilDestroyed(inject(DestroyRef)))
      .subscribe((p) => {
        this.id = p.get('id') ?? '';
        void this.load();
      });
  }

  /** The constructor already loaded once; the poller refetches on re-entry and then on the interval. */
  ionViewDidEnter(): void {
    this.poller.enter();
  }

  ionViewWillLeave(): void {
    this.poller.leave();
  }

  private async poll(): Promise<void> {
    if (this.busy() || this.loading() || !this.id) return;
    await this.load(true);
    this.poller.schedule(); // interval depends on the (possibly changed) status
  }

  /** `quiet` = poll: keeps the screen as is on failure and announces a new vendor reply. */
  protected async load(quiet = false): Promise<void> {
    if (!this.id) return;
    if (!quiet) { this.loading.set(true); this.error.set(null); }
    const mine = ++this.seq;
    try {
      const { value, etag } = await this.api.getSupportRequest(this.id);
      if (mine !== this.seq) return;
      this.apply(value, etag, quiet);
      this.pollFailures.set(0);
      this.notFound.set(false);
    } catch (e) {
      if (mine !== this.seq) return;
      const f = supportFailure(e);
      if (f.kind === 'unauthenticated') return void this.session.expire();
      if (f.kind === 'notFound' || f.kind === 'forbidden') {
        this.dead = true;
        this.poller.leave();
        if (f.kind === 'notFound') this.notFound.set(true);
        else this.error.set(f);
        return;
      }
      if (quiet) return void this.pollFailures.update((n) => n + 1);
      this.error.set(f);
    } finally {
      this.loading.set(false);
    }
  }

  /** Replaces the whole local detail and the ETag; announces a new non-own message, never on the first load. */
  private apply(value: SupportRequestDetail, etag: string, announce: boolean): void {
    const before = this.req()?.messages.length ?? 0;
    this.req.set(value);
    this.etag = etag;
    const added = value.messages.slice(before);
    const vendor = !this.first && announce ? added.filter((m) => !m.isOwn).pop() : undefined;
    if (vendor) {
      this.live.set(`Destek ekibinden yeni yanıt: ${vendor.body.slice(0, 120)}`);
      if (this.nearEnd()) setTimeout(() => this.toEnd());
      else this.fresh.set(true);
    }
    if (this.first) {
      this.first = false;
      setTimeout(() => this.toEnd());
    }
  }

  private nearEnd(): boolean {
    const el = this.end()?.nativeElement;
    return !el || el.getBoundingClientRect().top <= window.innerHeight + 80;
  }

  protected toEnd(): void {
    this.fresh.set(false);
    this.end()?.nativeElement.scrollIntoView?.({ block: 'end' });
  }

  protected async send(): Promise<void> {
    if (this.busy() || !this.canSend()) return;
    this.busy.set(true);
    this.notice.set(null);
    try {
      const { value, etag } = await this.api.addSupportMessage(this.id, { body: this.draft().trim() });
      this.seq++;
      this.apply(value, etag, false);
      this.draft.set('');
      this.live.set('Yanıtınız gönderildi.');
      setTimeout(() => { this.toEnd(); this.replyBox()?.nativeElement.focus(); });
    } catch (e) {
      const f = supportFailure(e);
      const closed = e instanceof ApiError && e.status === 409;
      if (f.kind === 'unauthenticated') this.session.expire();
      else if (closed) {
        this.notice.set({ cls: 'banner-warn', text: 'Talep kapatılmış; yanıtınız gönderilmedi.' });
        await this.load(true);
      } else if (f.kind === 'rateLimited') {
        this.notice.set({ cls: 'banner-info', text: `Çok fazla mesaj gönderdiniz. ${retryMinutes(e instanceof ApiError ? e.retryAfterSeconds : undefined)} dakika sonra tekrar deneyin.` });
      } else if (e instanceof NetworkError) {
        this.notice.set({ cls: 'banner-error', text: 'Gönderilemedi. Yanıtınız kaydedilmiş olabilir; ekranı yenileyin.' });
        await this.load(true); // never resend; the refetch shows whether it arrived
      } else {
        this.notice.set({ cls: 'banner-error', text: f.message });
      }
    } finally {
      this.busy.set(false);
    }
  }

  protected askClose(): void {
    if (this.busy() || this.offline()) return;
    this.closeAsk.set(true);
    setTimeout(() => document.getElementById('close-no')?.focus());
  }

  protected cancelClose(): void {
    this.closeAsk.set(false);
    setTimeout(() => document.getElementById('close-open')?.focus());
  }

  protected async close(): Promise<void> {
    if (this.busy() || this.offline()) return;
    this.busy.set(true);
    this.notice.set(null);
    try {
      const { value, etag } = await this.api.closeSupportRequest(this.id, this.etag);
      this.seq++;
      this.closeAsk.set(false);
      this.apply(value, etag, false);
      this.live.set('Talep kapatıldı.');
      this.notice.set({ cls: 'banner-info', text: 'Talep kapatıldı. Yeni sorun için yeni talep açın.' });
      this.poller.schedule();
    } catch (e) {
      const f = supportFailure(e);
      const code = e instanceof ApiError ? e.code : undefined;
      this.closeAsk.set(false);
      if (f.kind === 'unauthenticated') return void this.session.expire();
      if (code === 'STALE_VERSION' || code === 'PRECONDITION_REQUIRED' || (e instanceof ApiError && (e.status === 412 || e.status === 428))) {
        await this.load(true);
        this.notice.set({ cls: 'banner-warn', text: 'Talep siz bakarken değişti. Güncel hâli yüklendi; yine de kapatmak istiyorsanız tekrar deneyin.' });
      } else if (code === 'INVALID_STATE_TRANSITION') {
        await this.load(true);
        this.notice.set({ cls: 'banner-info', text: 'Bu talep zaten kapatılmış.' });
      } else if (e instanceof NetworkError) {
        await this.load(true);
        this.notice.set({ cls: 'banner-error', text: 'Kapatılamadı. Ekran yenilendi; durumu kontrol edip gerekirse tekrar deneyin.' });
      } else {
        this.notice.set({ cls: 'banner-error', text: f.message });
      }
    } finally {
      this.busy.set(false);
    }
  }
}
