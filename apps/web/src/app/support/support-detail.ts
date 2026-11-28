import { Component, DestroyRef, ElementRef, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiClient, SupportEvent, SupportMessage, SupportRequestDetail } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { lastTraceId } from './support-context';
import { BODY_MAX } from './support-new';
import { markSeen } from './support-list';
import { CATEGORY_LABELS, PRIORITY_LABELS, STATUS_INFO, actorText, eventText, statusBadge, statusLabel, supportFailure, visibleEvents, when } from './support-format';

export const POLL_MS = 20_000;
export const POLL_RESOLVED_MS = 5 * 60_000;

export type ThreadItem = { kind: 'message'; at: string; message: SupportMessage } | { kind: 'status'; at: string; text: string };

/** Messages plus status-change lines in time order (a message sorts before a status line of the same instant). */
export function buildThread(messages: readonly SupportMessage[], events: readonly SupportEvent[]): ThreadItem[] {
  const items: ThreadItem[] = [
    ...messages.map((m) => ({ kind: 'message', at: m.createdAt, message: m }) as ThreadItem),
    ...visibleEvents(events).filter((e) => e.eventType === 'STATUS_CHANGED' && e.toStatus).map((e) => ({ kind: 'status', at: e.occurredAt, text: `Durum: ${statusLabel(e.toStatus!)}` }) as ThreadItem),
  ];
  return items.map((it, i) => ({ it, i })).sort((a, b) => (a.it.at < b.it.at ? -1 : a.it.at > b.it.at ? 1 : a.it.kind === b.it.kind ? a.i - b.i : a.it.kind === 'message' ? -1 : 1)).map((x) => x.it);
}

/** `/destek/:id`: thread, composer (requester only), close. The ETag is replaced by every response and used only from memory. */
@Component({ selector: 'app-support-detail', imports: [RouterLink, ModalDirective], templateUrl: './support-detail.html' })
export class SupportDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private readonly thread = viewChild<ElementRef<HTMLElement>>('thread');

  protected readonly info = STATUS_INFO;
  protected readonly categoryLabels = CATEGORY_LABELS;
  protected readonly priorityLabels = PRIORITY_LABELS;
  protected readonly badge = statusBadge;
  protected readonly label = statusLabel;
  protected readonly when = when;
  protected readonly eventText = eventText;
  protected readonly actorText = actorText;
  protected readonly bodyMax = BODY_MAX;
  protected readonly skeleton = [1, 2, 3];
  /** Timeline starts collapsed on phones (< 768px). */
  protected readonly wide = typeof matchMedia === "undefined" || matchMedia("(min-width: 768px)").matches;

  protected readonly detail = signal<SupportRequestDetail | null>(null);
  protected readonly etag = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly notFound = signal(false);
  protected readonly error = signal<{ text: string; trace?: string } | null>(null);
  protected readonly notice = signal<{ tone: 'ok' | 'warn' | 'info' | 'error'; text: string } | null>(null);
  protected readonly live = signal('');
  protected readonly text = signal('');
  protected readonly sending = signal(false);
  protected readonly closing = signal(false);
  protected readonly confirmOpen = signal(false);
  protected readonly lostDraft = signal<string | null>(null);
  protected readonly pollFailures = signal(0);
  protected readonly created = !!(typeof history !== 'undefined' && (history.state as { created?: boolean } | null)?.created);

  protected readonly canReply = computed(() => { const d = this.detail(); return !!d && d.isOwn && d.status !== 'CLOSED'; });
  protected readonly canClose = computed(() => { const d = this.detail(); return !!d && d.status !== 'CLOSED' && (d.isOwn || this.canViewAll()); });
  protected readonly canViewAll = computed(() => !!this.session.currentUser()?.permissions.includes('Support.ViewAll'));
  protected readonly bannerText = computed(() => { const d = this.detail(); return d ? STATUS_INFO[d.status][d.isOwn ? 'own' : 'other'] : ''; });
  protected readonly items = computed(() => { const d = this.detail(); return d ? buildThread(d.messages, d.events) : []; });
  protected readonly timeline = computed(() => visibleEvents(this.detail()?.events ?? []));
  protected readonly requester = computed(() => { const d = this.detail(); return d ? (d.isOwn ? 'Siz' : d.requesterDisplayName) : ''; });

  private id = '';
  private inFlight = false;
  /** Every GET and every successful write takes a new number; a GET older than the last write or newer GET is dropped. */
  private seq = 0;
  private polling = false;
  private firstLoad = true;
  private timer: ReturnType<typeof setTimeout> | undefined;
  private readonly onVisible = () => { if (document.visibilityState === 'visible') void this.refresh(); };

  ngOnInit(): void {
    this.id = this.route.snapshot?.paramMap.get('id') ?? '';
    if (this.created) this.notice.set({ tone: 'ok', text: 'Talebiniz alındı. Destek ekibi yanıtladığında burada görürsünüz.' });
    // Ids are GUIDs; a legacy numeric id can never exist, so show not-found instead of a retryable error.
    if (/^\d+$/.test(this.id)) { this.loading.set(false); this.notFound.set(true); return; }
    document.addEventListener('visibilitychange', this.onVisible);
    this.destroyRef.onDestroy(() => { clearTimeout(this.timer); document.removeEventListener('visibilitychange', this.onVisible); this.gone = true; });
    void this.refresh(true);
  }
  private gone = false;

  /** Applies a response: replaces the state and the in-memory ETag. Announcements never fire on the first load. */
  private apply(d: SupportRequestDetail, etag: string, announce: boolean): void {
    const prev = this.detail();
    this.detail.set(d);
    this.etag.set(etag);
    markSeen(d.supportRequestId, d.updatedAt);
    if (announce && prev) {
      const fresh = d.messages.filter((m) => !m.isOwn && !prev.messages.some((p) => p.messageId === m.messageId));
      if (fresh.length) this.live.set(`Destek ekibinden yeni yanıt: ${fresh[fresh.length - 1].body.slice(0, 120)}`);
      else if (prev.status !== d.status) this.live.set(STATUS_INFO[d.status][d.isOwn ? 'own' : 'other']);
    }
    this.schedule();
  }

  private schedule(): void {
    clearTimeout(this.timer);
    const d = this.detail();
    if (this.gone || !d || d.status === 'CLOSED') return;
    this.timer = setTimeout(() => void this.refresh(), d.status === 'RESOLVED' ? POLL_RESOLVED_MS : POLL_MS);
  }

  /** Initial load, poll and refetch-after-conflict. A poll is skipped while a send or close is in flight or the tab is hidden. */
  protected async refresh(initial = false): Promise<void> {
    if (!initial && (this.inFlight || this.polling || document.visibilityState !== 'visible')) { this.schedule(); return; }
    const mySeq = ++this.seq;
    this.polling = true;
    try {
      const r = await this.api.getSupportRequest(this.id);
      if (this.gone || mySeq !== this.seq) return;
      const first = this.firstLoad;
      this.firstLoad = false;
      this.apply(r.value, r.etag, !first);
      this.pollFailures.set(0);
      this.error.set(null);
      this.loading.set(false);
      if (first) queueMicrotask(() => { const el = this.thread()?.nativeElement; if (el) el.scrollTop = el.scrollHeight; });
    } catch (e) {
      if (this.gone || mySeq !== this.seq) return;
      const f = supportFailure(e);
      this.loading.set(false);
      if (f.kind === 'notFound') { this.notFound.set(true); return; }
      if (initial || !this.detail()) this.error.set({ text: 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.', trace: f.traceId });
      else this.pollFailures.update((n) => n + 1); // silent while polling
      this.schedule();
    } finally {
      this.polling = false;
    }
  }

  protected async send(): Promise<void> {
    const body = this.text().trim();
    if (this.inFlight || !body || body.length > BODY_MAX || !this.canReply()) return; // synchronous guard, no idempotency key
    this.inFlight = true;
    this.sending.set(true);
    this.notice.set(null);
    const trace = lastTraceId();
    try {
      const r = await this.api.addSupportMessage(this.id, { body, ...(trace ? { lastTraceId: trace } : {}) });
      this.seq++; this.apply(r.value, r.etag, false); // the reply response carries the new ETag
      if (this.text().trim() === body) this.text.set(''); // never wipe text typed while sending
      this.live.set('Yanıtınız gönderildi.');
      queueMicrotask(() => { const el = this.thread()?.nativeElement; if (el) el.scrollTop = el.scrollHeight; document.getElementById('sp-reply')?.focus(); });
    } catch (e) {
      const f = supportFailure(e);
      if (f.kind === 'rate') this.notice.set({ tone: 'info', text: `Çok fazla mesaj gönderdiniz. ${f.minutes} dakika sonra tekrar deneyin.` });
      else if (f.kind === 'conflict-state') { this.lostDraft.set(body); if (this.text().trim() === body) this.text.set(''); this.notice.set({ tone: 'warn', text: 'Talep kapatılmış; yanıtınız gönderilmedi.' }); await this.refreshAfterConflict(); }
      else if (f.kind === 'network') { this.notice.set({ tone: 'error', text: 'Gönderilemedi. Yanıtınız kaydedilmiş olabilir; sayfayı yenileyip kontrol edin.' }); await this.refreshAfterConflict(); }
      else this.notice.set({ tone: 'error', text: f.kind === 'forbidden' ? 'Bu işlem için yetkiniz yok.' : f.kind === 'validation' ? (f.fieldErrors['body']?.[0] ?? 'Yanıt geçersiz.') : 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.' });
    } finally {
      this.inFlight = false;
      this.sending.set(false);
    }
  }

  private async refreshAfterConflict(): Promise<void> {
    this.inFlight = false;
    await this.refresh(true);
  }

  protected askClose(): void { this.confirmOpen.set(true); }
  protected cancelClose(): void { if (!this.closing()) this.confirmOpen.set(false); }

  protected async confirmClose(): Promise<void> {
    const etag = this.etag();
    if (this.inFlight || !etag) return;
    this.inFlight = true;
    this.closing.set(true);
    try {
      const r = await this.api.closeSupportRequest(this.id, etag);
      this.seq++; this.apply(r.value, r.etag, false);
      this.live.set('Talep kapatıldı.');
      this.confirmOpen.set(false);
      queueMicrotask(() => document.getElementById('sp-banner')?.focus());
    } catch (e) {
      const f = supportFailure(e);
      this.confirmOpen.set(false);
      if (f.kind === 'notFound') { this.notFound.set(true); }
      else if (f.kind === 'conflict-stale') { this.notice.set({ tone: 'warn', text: 'Talep siz bakarken değişti. Güncel hâli yüklendi; yine de kapatmak istiyorsanız tekrar deneyin.' }); await this.refreshAfterConflict(); }
      else if (f.kind === 'conflict-state') { this.notice.set({ tone: 'info', text: 'Bu talep zaten kapatılmış.' }); await this.refreshAfterConflict(); }
      else this.notice.set({ tone: 'error', text: f.kind === 'forbidden' ? 'Bu işlem için yetkiniz yok.' : f.kind === 'rate' ? `Çok fazla işlem yapıldı. ${f.minutes} dakika sonra tekrar deneyin.` : 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.' });
    } finally {
      this.inFlight = false;
      this.closing.set(false);
    }
  }

  protected onKey(event: KeyboardEvent): void {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) { event.preventDefault(); void this.send(); }
  }
  protected async copyTrace(code: string): Promise<void> {
    try { await navigator.clipboard.writeText(code); this.live.set('Kopyalandı.'); } catch { /* clipboard unavailable */ }
  }
}
