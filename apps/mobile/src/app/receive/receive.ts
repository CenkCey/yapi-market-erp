import { Component, ElementRef, DestroyRef, computed, inject, signal, viewChild, effect } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { IonContent } from '@ionic/angular';
import { ApiClient, ApiError, InvalidResponseError, NetworkError, ReplenishmentShipmentDetail, newIdempotencyKey } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { compareQty, formatDateTime, formatQty } from '../core/format';
import { SessionService } from '../core/session.service';
import { ConnectivityService } from '../core/connectivity';
import { deltaText, parseQuantityInput, toInput } from '../requests/status';
import { IconComponent } from '../shared/icon';
import { KeypadComponent } from '../shared/keypad';
import { PendingReceive, PendingReceiveStore } from './pending-receive';

interface Notice { cls: 'banner-warn' | 'banner-info' | 'banner-error'; text: string }

/** Remaining rows of the loaded receive list, passed as router state ("Sıradaki teslimat", client only, ADR-053). */
export interface QueuedShipment { shipmentId: number; name: string; sku: string }

/** Queue from navigation state; anything malformed is dropped (state is untyped history data). */
export function readQueue(state: unknown): QueuedShipment[] {
  const q = (state as { queue?: unknown } | undefined)?.queue;
  return Array.isArray(q) ? q.filter((x): x is QueuedShipment => Number.isSafeInteger(x?.shipmentId) && typeof x?.name === 'string' && typeof x?.sku === 'string') : [];
}

/** Result wording built from the response only; never computed locally. */
export function resultText(s: ReplenishmentShipmentDetail): { cls: string; title: string; note: string } {
  const f = (q: string) => formatQty(q, s.unit.allowsFractionalQuantity);
  const got = s.receivedQuantity ?? '0.000';
  if (s.status === 'RECEIVED') return { cls: 'banner-info', title: `${f(got)} / ${f(s.quantity)} teslim alındı`, note: 'Raf stoğuna işlendi.' };
  if (s.status === 'DISCREPANCY') {
    return { cls: 'banner-warn', title: `${f(got)} / ${f(s.quantity)} teslim alındı`, note: `Fark ${f(s.discrepancyQuantity ?? '0.000')} ${s.unit.name}: fark kaydedildi, yönetici bekliyor.` };
  }
  return { cls: 'banner-info', title: `Sevkiyat durumu: ${s.status}`, note: '' };
}

/** M06 receive. Key + body + If-Match are persisted BEFORE the POST and resent unchanged until an outcome is known (ADR-052). */
@Component({
  selector: 'app-receive',
  imports: [RouterLink, IonContent, IconComponent, KeypadComponent],
  templateUrl: './receive.html',
  host: { class: 'pg kpg' },
})
export class ReceiveComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  /** Write actions are disabled while the server is unreachable (product decision 2026-11-28). */
  protected readonly offline = inject(ConnectivityService).offline;
  private readonly store = inject(PendingReceiveStore);
  private readonly router = inject(Router);
  private id = 0;
  private etag = '';

  protected readonly ship = signal<ReplenishmentShipmentDetail | null>(null);
  protected readonly loading = signal(true);
  protected readonly loadError = signal<{ kind: FailureKind; message: string } | null>(null);
  protected readonly draft = signal('');
  protected readonly notice = signal<Notice | null>(null);
  protected readonly busy = signal(false);
  protected readonly zeroAsk = signal(false);
  protected readonly discardAsk = signal(false);
  /** Unknown outcome: the persisted record whose resend is offered; quantity is locked to it. */
  protected readonly unknown = signal<PendingReceive | null>(null);
  protected readonly result = signal<ReplenishmentShipmentDetail | null>(null);
  protected readonly formatQty = formatQty;
  protected readonly formatDateTime = formatDateTime;
  protected readonly resultText = resultText;
  protected readonly queue = signal<QueuedShipment[]>([]);
  protected readonly next = computed(() => this.queue()[0] ?? null);

  protected readonly parsed = computed(() => parseQuantityInput(this.draft(), true));
  protected readonly qtyError = computed<string | null>(() => {
    const s = this.ship();
    const raw = this.draft().trim();
    if (!s || raw === '') return null;
    const q = this.parsed();
    if (q === null) return 'Geçerli bir miktar yazın. Ondalık için virgül kullanın, binlik ayracı yazmayın.';
    if (!s.unit.allowsFractionalQuantity && !q.endsWith('.000')) return 'Bu birimde ondalık miktar girilemez.';
    if ((compareQty(q, s.quantity) ?? 0) > 0) return 'Gönderilen miktardan fazla teslim alınamaz.';
    return null;
  });
  private readonly serverError = signal<string | null>(null);
  protected readonly fieldError = computed(() => this.qtyError() ?? this.serverError());
  protected readonly valid = computed(() => this.parsed() !== null && this.qtyError() === null);
  protected readonly short = computed(() => {
    const s = this.ship();
    const q = this.parsed();
    return !!s && q !== null && this.valid() && compareQty(q, s.quantity) === -1;
  });

  protected readonly missing = computed(() => {
    const s = this.ship();
    const q = this.parsed();
    return s && q !== null ? (deltaText(s.quantity, q) ?? '').replace('+', '') : '';
  });

  /** Result heading gets focus when the result appears (screen readers announce the outcome). */
  private readonly resultTitle = viewChild<ElementRef<HTMLElement>>('resultTitle');

  constructor() {
    effect(() => this.resultTitle()?.nativeElement.focus());
    inject(ActivatedRoute)
      .paramMap.pipe(takeUntilDestroyed(inject(DestroyRef)))
      .subscribe((p) => {
        this.id = Number(p.get('id'));
        this.queue.set(readQueue(this.router.getCurrentNavigation()?.extras.state).filter((x) => x.shipmentId !== this.id));
        // Ionic may reuse the component for another shipment: drop everything of the previous one.
        this.unknown.set(null);
        this.result.set(null);
        this.notice.set(null);
        this.ship.set(null);
        this.draft.set('');
        this.zeroAsk.set(false);
        this.discardAsk.set(false);
        this.serverError.set(null);
        this.etag = '';
        void this.load(true); // returns early while a send is busy; send() reloads when it ends
      });
  }

  private get userId(): string | undefined {
    return this.session.currentUser()?.userId;
  }

  protected canWrite(): boolean {
    return !!this.session.currentUser()?.permissions.includes('Replenishment.Receive');
  }

  protected setDraft(value: string): void {
    this.draft.set(value);
    this.zeroAsk.set(false);
    this.serverError.set(null);
  }

  /** "Sıradaki teslimat": open the next loaded row and pass the rest on. */
  protected goNext(): Promise<boolean> {
    const [nx, ...rest] = this.queue();
    return this.router.navigate(['/teslim-al', nx.shipmentId], { state: { queue: rest } });
  }

  protected canRetry(kind: FailureKind): boolean {
    return kind !== 'forbidden' && kind !== 'unauthenticated';
  }

  protected async load(initial = false): Promise<void> {
    if (this.busy()) return;
    this.loadError.set(null);
    if (!this.ship()) this.loading.set(true);
    try {
      const { value, etag } = await this.api.getReplenishmentShipment(this.id);
      this.ship.set(value);
      this.etag = etag;
      const rec = await this.store.get(this.userId, this.id).catch(() => null);
      if (initial && rec) {
        if (value.status === 'IN_TRANSIT') this.lock(rec);
        else await this.settle(value, rec.receivedQuantity, rec); // outcome already visible on the server
      } else if (!this.unknown()) {
        if (value.status !== 'IN_TRANSIT') await this.settle(value, null);
        else if (this.draft() === '') this.draft.set(toInput(value.quantity)); // pre-filled with the shipped quantity, editable
      }
    } catch (e) {
      const f = describeFailure(e);
      this.loadError.set({ kind: f.kind, message: f.kind === 'notFound' ? 'Sevkiyat bulunamadı.' : f.message });
      if (f.kind === 'unauthenticated') this.session.expire();
    } finally {
      this.loading.set(false);
    }
  }

  private lock(rec: PendingReceive): void {
    this.unknown.set(rec);
    this.draft.set(toInput(rec.receivedQuantity));
  }

  /** Shipment is no longer IN_TRANSIT: success only when I received exactly the pending quantity, otherwise say someone else did. */
  private async settle(s: ReplenishmentShipmentDetail, pendingQty: string | null, rec: PendingReceive | null = null): Promise<void> {
    const userId = rec?.userId ?? this.userId;
    if (userId) await this.forget(userId, rec?.shipmentId ?? this.id);
    this.unknown.set(null);
    const mine = s.receivedBy?.userId === userId && s.receivedQuantity !== null;
    if (mine && (pendingQty === null || compareQty(s.receivedQuantity!, pendingQty) === 0)) {
      this.result.set(s);
    } else {
      this.notice.set({ cls: 'banner-info', text: 'Bu sevkiyat başka bir kullanıcı veya cihaz tarafından teslim alındı. Güncel hali gösteriliyor.' });
    }
  }

  /** A failing storage delete must never change a known outcome. */
  private async forget(userId: string, shipmentId: number): Promise<void> {
    try {
      await this.store.remove(userId, shipmentId);
    } catch {
      // The 24 h purge removes it later.
    }
  }

  protected submit(): Promise<void> {
    return this.send(null);
  }

  protected resend(): Promise<void> {
    return this.send(this.unknown());
  }

  private async send(existing: PendingReceive | null): Promise<void> {
    const s = this.ship();
    const userId = this.userId;
    if (this.busy() || this.offline() || !s || !userId || !this.canWrite()) return;
    this.busy.set(true); // synchronous guard against double taps
    try {
      this.notice.set(null);
      let rec = existing;
      if (!rec) {
        const open = this.unknown() ?? (await this.store.get(userId, this.id).catch(() => null));
        if (open) {
          this.lock(open);
          return void this.notice.set({ cls: 'banner-warn', text: 'Bu sevkiyat için sonucu bilinmeyen bir işlem var. Önce "Tekrar dene" veya "Durumu kontrol et" kullanın.' });
        }
        const q = this.parsed();
        if (q === null || !this.valid() || s.status !== 'IN_TRANSIT') return;
        if (compareQty(q, '0') === 0 && !this.zeroAsk()) return void this.zeroAsk.set(true);
        rec = { v: 1, userId, shipmentId: this.id, key: newIdempotencyKey(), receivedQuantity: q, ifMatch: this.etag, createdAt: Date.now() };
        try {
          await this.store.put(rec); // the POST must never leave before the record is durable
        } catch {
          return void this.notice.set({ cls: 'banner-error', text: 'Cihaz kaydı yazılamadı; güvenli olmadığı için teslim alma gönderilmedi.' });
        }
      }
      this.zeroAsk.set(false);
      try {
        const { value } = await this.api.receiveReplenishmentShipment(rec.shipmentId, rec.receivedQuantity, rec.ifMatch, rec.key);
        if (rec.shipmentId === this.id) {
          this.unknown.set(null);
          this.result.set(value);
        }
        await this.forget(userId, rec.shipmentId);
      } catch (e) {
        if (e instanceof NetworkError) {
          // No connection (or 5 s timeout): the request was aborted, so the operation is cancelled, never resent later.
          // A request that did reach the server is caught on resubmit by If-Match (STALE_VERSION -> reconcile).
          await this.forget(userId, rec.shipmentId);
          if (rec.shipmentId === this.id) {
            this.unknown.set(null);
            this.notice.set({ cls: 'banner-error', text: 'Sunucuya ulaşılamadı; teslim alma iptal edildi. Bağlantı gelince yeniden gönderin.' });
          }
        } else if (rec.shipmentId === this.id) await this.explain(e, rec); // screen moved meanwhile: leave the record for the list/Home card
      }
    } finally {
      this.busy.set(false);
      if (this.ship()?.shipmentId !== this.id && !this.loading() && !this.loadError()) void this.load(true);
    }
  }

  /** Reload after STALE_VERSION / INVALID_STATE_TRANSITION. Called while `busy`, so it fetches directly. */
  private async reconcile(rec: PendingReceive): Promise<void> {
    try {
      const { value, etag } = await this.api.getReplenishmentShipment(this.id);
      this.ship.set(value);
      this.etag = etag;
      await this.forget(rec.userId, rec.shipmentId);
      this.unknown.set(null);
      if (value.status === 'IN_TRANSIT') {
        this.draft.set(toInput(value.quantity));
        this.notice.set({ cls: 'banner-warn', text: 'Sevkiyat değişti. Güncel hali yüklendi; kontrol edip tekrar deneyin.' });
      } else await this.settle(value, rec.receivedQuantity, rec);
    } catch {
      // Outcome still unknown: keep the record so the user can check again.
      this.lock(rec);
      this.notice.set({ cls: 'banner-warn', text: 'Güncel durum alınamadı. "Durumu kontrol et" ile tekrar deneyin.' });
    }
  }

  protected async checkStatus(): Promise<void> {
    const rec = this.unknown();
    if (this.busy() || !rec) return;
    this.busy.set(true);
    this.notice.set(null);
    try {
      const { value, etag } = await this.api.getReplenishmentShipment(rec.shipmentId);
      if (rec.shipmentId !== this.id) return;
      this.ship.set(value);
      this.etag = etag;
      if (value.status === 'IN_TRANSIT') {
        // A timed-out POST may still be running: keep the record and lock; a same-key resend is safe.
        this.notice.set({ cls: 'banner-info', text: 'Sevkiyat hâlâ yolda görünüyor; işlem sunucuda sürüyor olabilir. "Tekrar dene" aynı anahtarla güvenle yineler.' });
      } else await this.settle(value, rec.receivedQuantity, rec);
    } catch (e) {
      const f = describeFailure(e);
      this.notice.set({ cls: 'banner-error', text: f.message });
      if (f.kind === 'unauthenticated') this.session.expire();
    } finally {
      this.busy.set(false);
    }
  }

  protected async discard(): Promise<void> {
    const rec = this.unknown();
    if (this.busy() || !rec) return;
    this.busy.set(true);
    try {
      await this.store.remove(rec.userId, rec.shipmentId);
    } catch {
      this.busy.set(false);
      return void this.notice.set({ cls: 'banner-error', text: 'Kayıt silinemedi; işlem kilitli kalır. Tekrar deneyin.' });
    }
    this.busy.set(false);
    this.unknown.set(null);
    this.discardAsk.set(false);
    const s = this.ship();
    this.draft.set(s ? toInput(s.quantity) : '');
    this.notice.set({ cls: 'banner-warn', text: 'Bekleyen işlem bırakıldı. Sevkiyatın durumunu kontrol etmek için listeyi yenileyin.' });
  }

  private async explain(e: unknown, rec: PendingReceive): Promise<void> {
    const status = e instanceof ApiError ? e.status : 0;
    const code = e instanceof ApiError ? e.code : undefined;
    if (code === 'STALE_VERSION' || code === 'INVALID_STATE_TRANSITION') return this.reconcile(rec);
    // Only these definite rejections delete the record; every other outcome (5xx, 401, 408, 412, 413, 422, 429...) stays locked.
    if (![400, 403, 404, 409, 415, 428].includes(status)) {
      this.lock(rec);
      this.notice.set({ cls: 'banner-warn', text: 'Yanıt alınamadı veya işlem tamamlanamadı: teslim alma kaydedilmiş olabilir. "Tekrar dene" aynı işlemi güvenle yineler.' });
      if (status === 401) this.session.expire();
      return;
    }
    await this.forget(rec.userId, rec.shipmentId);
    this.unknown.set(null);
    if (code === 'QUANTITY_EXCEEDS_SHIPPED') this.serverError.set('Gönderilen miktardan fazla teslim alınamaz.');
    else if (code === 'FRACTION_NOT_ALLOWED') this.serverError.set('Bu birimde ondalık miktar girilemez.');
    else {
      const f = describeFailure(e);
      this.notice.set({ cls: 'banner-error', text: f.message });
      if (f.kind === 'notFound') {
        this.ship.set(null);
        this.loadError.set({ kind: 'notFound', message: 'Sevkiyat bulunamadı.' });
      }
    }
  }
}
