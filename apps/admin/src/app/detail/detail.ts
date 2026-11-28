import {
  Component, DestroyRef, ElementRef, HostListener, Injector, OnInit, afterNextRender, computed, effect, inject, signal, viewChild,
} from '@angular/core';
import { Title } from '@angular/platform-browser';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiError, PlatformApi } from '../core/api';
import {
  BANNER, PRIORITY_GLYPH, STATUS_ICON, STATUS_TONE, categoryLabel, fmtDateTime, priorityLabel, relative, statusLabel,
} from '../core/format';
import { transitionsFrom } from '../core/transitions';
import type { SupportPriority, SupportRequestDetail, SupportStatus, Versioned } from '../core/types';

export interface Alert {
  kind: 'error' | 'warn' | 'success';
  text: string;
  trace?: string | null;
  retry?: { label: string; run: () => void };
  focus?: boolean;
}

interface Action {
  label: string;
  done: string;
  run: (etag: string) => Promise<Versioned<SupportRequestDetail>>;
  stillAllowed: (d: SupportRequestDetail) => boolean;
}

type Entry =
  | { kind: 'msg'; at: string; id: number; name: string; own: boolean; tag: string | null; body: string }
  | { kind: 'evt'; at: string; id: number; text: string; actor: string; tag: string };

export const PRIORITIES: ReadonlyArray<SupportPriority> = ['LOW', 'NORMAL', 'HIGH'];
const POLL_MS = 30_000;

/** Pure: one display line per event, or null for events that are never rendered (CREATED is the first bubble, VIEWED is ignored). */
export function eventLine(e: { eventType: string; fromStatus: string | null; toStatus: string | null; fromPriority: string | null; toPriority: string | null }): string | null {
  switch (e.eventType) {
    case 'CREATED':
    case 'VIEWED':
      return null;
    case 'STATUS_CHANGED':
      return `Durum: ${statusLabel(e.fromStatus)} → ${statusLabel(e.toStatus)}`;
    case 'PRIORITY_CHANGED':
      return e.fromPriority && e.toPriority ? `Öncelik: ${priorityLabel(e.fromPriority)} → ${priorityLabel(e.toPriority)}` : 'Öncelik değişti';
    case 'CLOSED':
      return 'Müşteri tarafından kapatıldı';
    default:
      return 'Güncelleme';
  }
}

@Component({
  selector: 'app-detail',
  imports: [RouterLink],
  templateUrl: './detail.html',
})
export class DetailComponent implements OnInit {
  private readonly api = inject(PlatformApi);
  private readonly route = inject(ActivatedRoute);
  private readonly title = inject(Title);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);

  protected readonly id = this.route.snapshot.paramMap.get('id') ?? '';
  protected readonly detail = signal<SupportRequestDetail | null>(null);
  /** Held ETag, replaced by every response that carries one; sent unchanged as If-Match. */
  protected readonly etag = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly notFound = signal(false);
  protected readonly loadError = signal<{ trace: string | null } | null>(null);
  protected readonly busy = signal(false);
  protected readonly alert = signal<Alert | null>(null);
  protected readonly live = signal('');
  protected readonly draft = signal('');
  protected readonly followUp = signal<SupportStatus | ''>('');
  protected readonly lostDraft = signal<string | null>(null);
  protected readonly pollFailures = signal(0);
  protected readonly priorities = PRIORITIES;
  /** Bumped by every applied response; a poll that started before a newer apply is discarded. */
  private applySeq = 0;
  private readonly alertBox = viewChild<ElementRef<HTMLElement>>('alertBox');
  private readonly statusHeading = viewChild<ElementRef<HTMLElement>>('statusHeading');

  protected readonly c = { statusLabel, priorityLabel, categoryLabel, fmtDateTime, relative, PRIORITY_GLYPH, STATUS_ICON, STATUS_TONE, BANNER, transitionsFrom };
  protected readonly closed = computed(() => this.detail()?.status === 'CLOSED');
  protected readonly entries = computed<Entry[]>(() => {
    const d = this.detail();
    if (!d) return [];
    const out: Entry[] = d.messages.map((m) => ({
      kind: 'msg' as const, at: m.createdAt, id: m.messageId, own: m.isOwn, body: m.body,
      name: m.isOwn ? 'Siz' : m.authorDisplayName, tag: m.authorRealm === 'PLATFORM' ? (m.isOwn ? null : 'Destek') : 'Müşteri',
    }));
    for (const e of d.events) {
      const text = eventLine(e);
      if (text) out.push({ kind: 'evt', at: e.occurredAt, id: e.eventId, text, actor: e.actorDisplayName, tag: e.actorRealm === 'PLATFORM' ? 'Destek' : 'Müşteri' });
    }
    // Messages sort before events at the same instant.
    return out.sort((a, b) => a.at.localeCompare(b.at) || (a.kind === b.kind ? 0 : a.kind === 'msg' ? -1 : 1));
  });
  /** Aside timeline: every event incl. CREATED (the thread hides it), never VIEWED. */
  protected readonly timeline = computed(() =>
    (this.detail()?.events ?? []).flatMap((e) => {
      const text = e.eventType === 'CREATED' ? 'Talep oluşturuldu' : eventLine(e);
      return text ? [{ id: e.eventId, text, actor: e.actorDisplayName, tag: e.actorRealm === 'PLATFORM' ? 'Destek' : 'Müşteri', at: e.occurredAt }] : [];
    }));

  constructor() {
    effect(() => {
      if (this.alert()?.focus) afterNextRender(() => this.alertBox()?.nativeElement.focus(), { injector: this.injector });
    });
  }

  ngOnInit(): void {
    void this.load();
    const tick = () => document.visibilityState === 'visible' && void this.poll();
    const timer = setInterval(tick, POLL_MS);
    document.addEventListener('visibilitychange', tick);
    this.destroyRef.onDestroy(() => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', tick);
    });
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onUnload(ev: BeforeUnloadEvent): void {
    if (this.draft().trim()) ev.preventDefault();
  }

  // ---- loading -------------------------------------------------------------------------------------------------

  protected async load(): Promise<void> {
    this.loading.set(true);
    this.loadError.set(null);
    try {
      await this.refetch(true);
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      if (e.status === 404) this.notFound.set(true);
      else this.loadError.set({ trace: e.traceId });
    } finally {
      this.loading.set(false);
    }
  }

  /** GET and replace the whole state + ETag. Throws ApiError. */
  private async refetch(first = false): Promise<SupportRequestDetail> {
    const v = await this.api.get(this.id);
    this.apply(v);
    if (first) this.title.setTitle(`Destek Yönetimi – Talep #${v.body.number}`);
    return v.body;
  }

  private apply(v: Versioned<SupportRequestDetail>): void {
    this.applySeq++;
    this.detail.set(v.body);
    this.etag.set(v.etag);
    const allowed = this.c.transitionsFrom(v.body.status).map((t) => t.to as string);
    if (this.followUp() && !allowed.includes(this.followUp())) this.followUp.set('');
  }

  private async poll(): Promise<void> {
    const d = this.detail();
    if (!d || d.status === 'CLOSED' || this.busy() || this.loading()) return;
    const before = d.messages.filter((m) => m.authorRealm === 'COMPANY').length;
    const seq = this.applySeq;
    try {
      const v = await this.api.get(this.id);
      if (seq !== this.applySeq || this.busy()) return; // a write response is newer than this poll
      this.apply(v);
      const after = v.body;
      this.pollFailures.set(0);
      if (after.messages.filter((m) => m.authorRealm === 'COMPANY').length > before) this.live.set('Müşteriden yeni mesaj.');
    } catch {
      this.pollFailures.update((n) => n + 1);
    }
  }

  // ---- writes --------------------------------------------------------------------------------------------------

  protected changeStatus(to: SupportStatus, label: string): void {
    void this.guarded({
      label,
      done: `Durum: ${statusLabel(to)} olarak güncellendi.`,
      run: (etag) => this.api.changeStatus(this.id, to, etag),
      stillAllowed: (d) => this.c.transitionsFrom(d.status).some((t) => t.to === to),
    }, true);
  }

  protected changePriority(p: SupportPriority): void {
    const d = this.detail();
    if (!d || d.priority === p) return;
    void this.guarded({
      label: `öncelik ${priorityLabel(p).toLowerCase()}`,
      done: `Öncelik: ${priorityLabel(p)}.`,
      run: (etag) => this.api.changePriority(this.id, p, etag),
      stillAllowed: (cur) => cur.status !== 'CLOSED' && cur.priority !== p,
    }, false);
  }

  private async guarded(action: Action, focusHeading: boolean): Promise<void> {
    if (this.busy()) return; // single in-flight guard for status, priority and reply
    this.busy.set(true);
    this.alert.set(null);
    try {
      const v = await this.withEtag(action.run);
      this.apply(v);
      this.live.set(action.done);
      if (focusHeading) afterNextRender(() => this.statusHeading()?.nativeElement.focus(), { injector: this.injector });
    } catch (e) {
      await this.writeFailed(e, action);
    } finally {
      this.busy.set(false);
    }
  }

  /** Send with the held ETag; a missing ETag refetches first, a 428 refetches silently and retries exactly once. */
  private async withEtag(run: Action['run']): Promise<Versioned<SupportRequestDetail>> {
    if (!this.etag()) await this.refetch();
    try {
      return await run(this.etag()!);
    } catch (e) {
      if (e instanceof ApiError && e.status === 428) {
        await this.refetch();
        return run(this.etag()!);
      }
      throw e;
    }
  }

  private async writeFailed(e: unknown, action: Action): Promise<void> {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401 || e.code === 'PASSWORD_CHANGE_REQUIRED') return; // session hook redirects
    const before = this.detail();
    if (e.status === 409) {
      const after = await this.refetchQuiet();
      if (e.code === 'STALE_VERSION') {
        const diff = before && after ? this.diff(before, after) : '';
        this.alert.set({
          kind: 'warn',
          focus: true,
          text: `Talep siz bakarken değişti. Güncel hâli yüklendi ve yaptığınız değişiklik uygulanmadı.${diff ? ' ' + diff + '.' : ''}`,
          retry: after && action.stillAllowed(after) ? { label: `Yine de ${action.label}`, run: () => void this.guarded(action, false) } : undefined,
        });
      } else {
        this.alert.set({ kind: 'warn', focus: true, text: `Bu işlem artık yapılamaz (talep ${statusLabel(after?.status ?? null) || 'değişti'}). Güncel hâli yüklendi.` });
      }
      return;
    }
    this.genericWriteError(e);
  }

  private genericWriteError(e: ApiError): void {
    this.alert.set({
      kind: 'error',
      focus: true,
      text: e.status === 404 ? 'Talep bulunamadı.' : 'İşlem tamamlanamadı. Talebin güncel durumunu kontrol edin.',
      trace: e.traceId,
      // Never a blind resend: the write may have succeeded.
      retry: { label: 'Güncel hâli yükle', run: () => void this.refetchQuiet() },
    });
  }

  private async refetchQuiet(): Promise<SupportRequestDetail | null> {
    try {
      return await this.refetch();
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) this.notFound.set(true);
      return null;
    }
  }

  private diff(before: SupportRequestDetail, after: SupportRequestDetail): string {
    const cust = (d: SupportRequestDetail) => d.messages.filter((m) => m.authorRealm === 'COMPANY').length;
    const parts: string[] = [];
    if (cust(after) > cust(before)) parts.push(`${cust(after) - cust(before)} yeni müşteri mesajı`);
    if (before.status !== after.status) parts.push(`Durum artık: ${statusLabel(after.status)}`);
    if (before.priority !== after.priority) parts.push(`Öncelik artık: ${priorityLabel(after.priority)}`);
    return parts.join(' · ');
  }

  // ---- reply ---------------------------------------------------------------------------------------------------

  protected onKey(ev: KeyboardEvent): void {
    if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) {
      ev.preventDefault();
      void this.send();
    }
  }

  protected async send(): Promise<void> {
    const text = this.draft().trim();
    if (!text || this.busy() || this.closed()) return;
    this.busy.set(true);
    this.alert.set(null);
    const follow = this.followUp();
    let sent: Versioned<SupportRequestDetail>;
    try {
      sent = await this.api.addMessage(this.id, text); // no If-Match for a reply
    } catch (e) {
      this.busy.set(false);
      await this.replyFailed(e, text);
      return;
    }
    this.apply(sent);
    this.draft.set('');
    this.followUp.set('');
    this.live.set('Yanıtınız gönderildi.');
    if (follow && sent.etag) {
      try {
        this.apply(await this.api.changeStatus(this.id, follow, sent.etag));
        this.live.set(`Yanıtınız gönderildi. Durum: ${statusLabel(follow)} olarak güncellendi.`);
      } catch (e) {
        await this.followFailed(e);
      }
    }
    this.busy.set(false);
  }

  private async replyFailed(e: unknown, text: string): Promise<void> {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401 || e.code === 'PASSWORD_CHANGE_REQUIRED') return;
    if (e.status === 409) {
      const after = await this.refetchQuiet();
      if (after?.status === 'CLOSED') {
        this.lostDraft.set(text);
        this.draft.set('');
        this.alert.set({ kind: 'warn', focus: true, text: 'Müşteri talebi kapattı. Yanıtınız gönderilmedi.' });
      } else {
        this.alert.set({ kind: 'warn', focus: true, text: 'Bu işlem artık yapılamaz. Güncel hâli yüklendi; yanıtınız yerinde duruyor.' });
      }
    } else if (e.status === 400) {
      this.alert.set({ kind: 'error', focus: true, text: 'Metinde geçersiz karakter var.', trace: e.traceId });
    } else {
      this.genericWriteError(e);
    }
  }

  private async followFailed(e: unknown): Promise<void> {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401 || e.code === 'PASSWORD_CHANGE_REQUIRED') return;
    if (e.status === 409) await this.refetchQuiet();
    const reason =
      e.code === 'STALE_VERSION' ? 'talep bu sırada değişti'
      : e.code === 'INVALID_STATE_TRANSITION' ? 'bu geçiş artık yapılamıyor'
      : 'beklenmeyen bir hata oluştu';
    this.alert.set({ kind: 'warn', focus: true, text: `Yanıtınız gönderildi, ancak durum değiştirilemedi: ${reason}. Durumu elle değiştirin.`, trace: e.traceId });
  }

  protected copy(text: string): void {
    void navigator.clipboard?.writeText(text);
  }
}
