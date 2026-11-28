import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiClient, ApiError, ReplenishmentRequest, ReplenishmentShipmentDetail } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import {
  Attempt, HOLD_PRESETS, MAX_REASON, Notice, REASON_PRESETS, ReplenishmentStatusComponent, ShipmentStatusComponent, keyFor, parseReplQuantity, parseShipQuantity,
  replStatusLabel, triggerLabel, triggerRef,
} from './repl-common';
import { ShipDialogMode, ShipOutcome, ShipmentDialogComponent } from './ship-dialog';

export const REMAINDER_PRESETS = ['Ürün artık gerekmiyor', 'Tedarik edilemiyor', 'Yanlış talep'];
export type ReplDialog = 'edit' | 'cancel' | 'start' | 'hold' | 'ship' | 'remainder';
type Action = ReplDialog | 'prepare';
type FulfilAction = 'start' | 'prepare' | 'hold' | 'ship' | 'remainder';

const KNOWN = ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED', 'COMPLETED', 'CANCELLED'];
const toInput = (q: string): string => q.replace(/\.?0+$/, '').replace('.', ',') || '0';

/** `/stok/ikmal/:replenishmentRequestId`. Every write carries the detail ETag; the server owns every rule and number. */
@Component({ selector: 'app-repl-detail', imports: [RouterLink, ReplenishmentStatusComponent, ShipmentStatusComponent, ShipmentDialogComponent, ModalDirective], templateUrl: './repl-detail.html' })
export class ReplenishmentDetailComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly session = inject(SessionService);
  private etag = '';
  private attempt: Attempt | null = null;
  private timer: ReturnType<typeof setTimeout> | undefined;
  private hlTimer: ReturnType<typeof setTimeout> | undefined;

  protected readonly formatDateTime = formatDateTime;
  protected readonly formatQuantity = formatQuantity;
  protected readonly triggerLabel = triggerLabel;
  protected readonly triggerRef = triggerRef;
  protected readonly statusLabel = replStatusLabel;
  protected readonly presets = REASON_PRESETS;
  protected readonly holdPresets = HOLD_PRESETS;
  protected readonly maxReason = MAX_REASON;
  protected readonly toNum = (q: string): number => Number(toMillis(q) ?? 0n);
  protected readonly hasTransit = computed(() => (this.req()?.shipments ?? []).some((s) => s.status === 'IN_TRANSIT'));
  protected readonly remainderPresets = REMAINDER_PRESETS;
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly req = signal<ReplenishmentRequest | null>(null);
  protected readonly dialog = signal<ReplDialog | null>(null);
  protected readonly busy = signal<Action | null>(null);
  protected readonly dialogError = signal<Notice | null>(null);
  protected readonly fulfilNotice = signal<Notice | null>(null);
  protected readonly fieldError = signal<string | null>(null);
  protected readonly notice = signal<Notice | null>(null);
  protected readonly flashMsg = signal<Notice | null>(null);
  protected readonly forbiddenNow = signal(false);
  protected readonly highlight = signal<number | null>(null);
  protected readonly shipDlg = signal<{ s: ReplenishmentShipmentDetail; mode: ShipDialogMode } | null>(null);
  protected readonly opening = signal<number | null>(null);
  /** Resolution data per shipment, loaded only when a RESOLVED row exists (W10 7.3). */
  protected readonly resolved = signal<Record<number, ReplenishmentShipmentDetail>>({});
  protected readonly qtyText = signal('');
  protected readonly reasonText = signal('');

  private readonly perms = computed(() => this.session.currentUser()?.permissions ?? []);
  protected readonly hasEdit = computed(() => this.perms().includes('Replenishment.Edit'));
  protected readonly hasReceive = computed(() => this.perms().includes('Replenishment.Receive') && !this.forbiddenNow());
  protected readonly hasResolve = computed(() => this.perms().includes('Discrepancy.Resolve') && !this.forbiddenNow());
  protected readonly hasRemainder = computed(() => this.perms().includes('Replenishment.CancelRemainder') && !this.forbiddenNow());
  protected readonly canRemainder = computed(() => this.hasRemainder() && ['PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED'].includes(this.req()?.status ?? ''));
  protected readonly transitCount = computed(() => (this.req()?.shipments ?? []).filter((s) => s.status === 'IN_TRANSIT').length);
  protected readonly discCount = computed(() => (this.req()?.shipments ?? []).filter((s) => s.status === 'DISCREPANCY').length);
  protected readonly showDiscCol = computed(() => (this.req()?.shipments ?? []).some((s) => (toMillis(s.discrepancyQuantity ?? '') ?? 0n) > 0n));
  /** Display sums of server values (W10 7.1). */
  protected readonly receivedSum = computed(() => millisToCanonical((this.req()?.shipments ?? []).reduce((n, s) => n + (toMillis(s.receivedQuantity ?? '') ?? 0n), 0n)));
  protected readonly discSum = computed(() => millisToCanonical((this.req()?.shipments ?? []).reduce((n, s) => n + (toMillis(s.discrepancyQuantity ?? '') ?? 0n), 0n)));
  protected readonly cancelledM = computed(() => toMillis(this.req()?.cancelled ?? '') ?? 0n);
  protected readonly hasCancelled = computed(() => this.cancelledM() > 0n);
  protected readonly showCancelledTile = computed(() => this.cancelledM() > 0n || ['COMPLETED', 'CANCELLED'].includes(this.req()?.status ?? ''));
  /** Outcome preview from the loaded detail (W10 6.3); the response status wins afterwards. */
  protected readonly remainderPreview = computed(() => {
    const r = this.req();
    if (!r) return '';
    if ((toMillis(r.shipped) ?? 0n) === 0n) return 'Rezerv serbest bırakılır, talep iptal edilmiş olur.';
    return this.transitCount() > 0
      ? 'Rezerv serbest bırakılır. Yoldaki sevkler teslim alınana kadar talep Sevk edildi durumunda kalır.'
      : 'Rezerv serbest bırakılır, talep tamamlanır.';
  });
  protected readonly hasFulfil = computed(() => this.perms().includes('Replenishment.Fulfil') && !this.forbiddenNow());
  /** UX hint only: the API enforces the state and permission. */
  protected readonly canAct = computed(() => this.hasEdit() && !this.forbiddenNow() && this.req()?.status === 'CREATED');
  protected readonly readOnlyCreated = computed(() => this.req()?.status === 'CREATED' && !this.canAct() && !this.hasFulfil());
  protected readonly lockedBanner = computed(() => this.hasEdit() && !this.flashMsg() && ['PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'].includes(this.req()?.status ?? ''));
  protected readonly unknownStatus = computed(() => !KNOWN.includes(this.req()?.status ?? 'CREATED'));
  protected readonly events = computed(() => [...(this.req()?.events ?? [])].sort((a, b) => a.eventId - b.eventId));
  protected readonly holdReason = computed(() => [...this.events()].reverse().find((e) => e.type === 'PUT_ON_HOLD')?.reason ?? null);
  protected readonly meterPct = computed(() => {
    const r = this.req();
    const s = toMillis(r?.shelfQuantityAtTrigger ?? ''), m = toMillis(r?.shelfMinimumAtTrigger ?? '');
    return s === null || m === null || m <= 0n ? 0 : Math.min(100, Math.max(0, Number((s * 100n) / m)));
  });
  protected readonly atMinimum = computed(() => {
    const r = this.req();
    return !!r && toMillis(r.shelfQuantityAtTrigger) === toMillis(r.shelfMinimumAtTrigger);
  });

  // --- display arithmetic on server values (presentation only) ---
  private readonly reservedM = computed(() => toMillis(this.req()?.reserved ?? '') ?? 0n);
  private readonly remainingM = computed(() => toMillis(this.req()?.remaining ?? '') ?? 0n);
  protected readonly uncovered = computed(() => (this.remainingM() > this.reservedM() ? millisToCanonical(this.remainingM() - this.reservedM()) : null));
  protected readonly showFulfil = computed(() => {
    const r = this.req();
    if (!r) return false;
    if (['PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED', 'COMPLETED'].includes(r.status)) return true;
    if (r.status === 'CREATED') return this.hasFulfil();
    return r.status === 'CANCELLED' && ((toMillis(r.shipped) ?? 0n) > 0n || this.cancelledM() > 0n);
  });
  protected readonly bars = computed(() => {
    const q = toMillis(this.req()?.quantity ?? '') ?? 0n;
    if (q <= 0n) return { shipped: 0, reserved: 0, cancelled: 0 };
    const shipped = Math.min(100, Number(((toMillis(this.req()?.shipped ?? '') ?? 0n) * 10000n) / q) / 100);
    const reserved = Math.min(100 - shipped, Number((this.reservedM() * 10000n) / q) / 100);
    return { shipped, reserved, cancelled: Math.min(100 - shipped - reserved, Number((this.cancelledM() * 10000n) / q) / 100) };
  });
  /** Which Depo buttons exist (section 6.4). */
  protected readonly actions = computed(() => {
    const r = this.req();
    const none = { start: false, prepare: null as string | null, hold: false, ship: false };
    if (!r || !this.hasFulfil()) return none;
    const reserved = this.reservedM() > 0n;
    switch (r.status) {
      case 'CREATED': return { ...none, start: true };
      case 'ON_HOLD': return { ...none, prepare: 'Hazırla' };
      case 'PREPARING': return { start: false, prepare: this.uncovered() ? 'Rezervi tamamla' : null, hold: true, ship: reserved };
      case 'PARTIALLY_SHIPPED': return reserved
        ? { start: false, prepare: this.uncovered() ? 'Rezervi tamamla' : null, hold: true, ship: true }
        : { ...none, prepare: 'Hazırla' };
      default: return none;
    }
  });

  private readonly parsed = computed(() => parseReplQuantity(this.qtyText(), this.req()?.unit.allowsFractionalQuantity ?? false));
  private readonly shipParsed = computed(() => parseShipQuantity(this.qtyText(), this.req()?.unit.allowsFractionalQuantity ?? false, this.reservedM(), this.req()?.unit.code ?? ''));
  protected readonly qtyError = computed(() => {
    if (this.qtyText() === '') return null;
    return (this.dialog() === 'ship' ? this.shipParsed() : this.parsed()).error;
  });
  protected readonly unchanged = computed(() => {
    const v = this.parsed().value;
    return v !== null && toMillis(v) === toMillis(this.req()?.quantity ?? '');
  });
  protected readonly consequence = computed(() => {
    const v = this.shipParsed().value;
    const q = v === null ? null : toMillis(v);
    if (q === null) return null;
    const u = this.req()?.unit.code ?? '';
    const f = (m: bigint) => `${formatQuantity(millisToCanonical(m))} ${u}`;
    const tail = ' Ürünler depo stoğundan düşer ve Yolda stoğuna geçer.';
    if (q === this.remainingM()) return `Talep tamamen sevk edilmiş olur.${tail}`;
    if (q < this.reservedM()) return `${f(this.reservedM() - q)} rezerv saklanır; ${f(this.remainingM() - q)} kalır.${tail}`;
    return `${f(this.remainingM() - q)} için yeni rezerv gerekecek.${tail}`;
  });
  protected readonly reasonError = computed(() => (this.reasonText().trim() ? null : this.dialog() === 'hold' ? 'Bekleme nedenini yazın.' : 'İptal nedenini yazın.'));

  ngOnInit(): void {
    void this.load();
  }

  ngOnDestroy(): void {
    clearTimeout(this.timer);
    clearTimeout(this.hlTimer);
  }

  protected id(): number {
    return Number(this.route.snapshot.paramMap.get('replenishmentRequestId'));
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.failure.set(null);
    await this.fetch();
  }

  private async fetch(): Promise<boolean> {
    try {
      const r = await this.api.getReplenishmentRequest(this.id());
      this.req.set(r.value);
      this.etag = r.etag;
      this.attempt = null;
      this.state.set('ready');
      if (r.value.shipments.some((x) => x.status === 'RESOLVED')) void this.loadResolved();
      return true;
    } catch (e) {
      this.failure.set(describeFailure(e));
      this.state.set('error');
      return false;
    }
  }

  private async loadResolved(): Promise<void> {
    try {
      const p = await this.api.listReplenishmentShipments({ requestId: this.id(), status: ['RESOLVED'], pageSize: 100 });
      this.resolved.set(Object.fromEntries(p.items.map((i) => [i.shipmentId, i])));
    } catch { /* the line is optional; omit it without a spinner */ }
  }

  protected async openShip(shipmentId: number, mode: ShipDialogMode): Promise<void> {
    if (this.opening() !== null) return;
    this.opening.set(shipmentId);
    try {
      this.shipDlg.set({ s: (await this.api.getReplenishmentShipment(shipmentId)).value, mode });
    } catch (e) {
      this.notice.set({ cls: 'alert-error', text: describeFailure(e).message });
    } finally {
      this.opening.set(null);
    }
  }

  protected async onShipFinished(out: ShipOutcome | null): Promise<void> {
    this.shipDlg.set(null);
    if (!out) return;
    if (out.forbidden) this.forbiddenNow.set(true);
    this.flashMsg.set(null);
    this.notice.set(null);
    if (out.reload) await this.fetch();
    if (out.notice) {
      if (out.problem) this.notice.set(out.notice);
      else this.flash(out.notice, out.persistent);
    }
    if (out.highlight) this.flashHighlight(out.highlight);
    this.focusSoon('r-h1');
  }

  protected goSevkler(ev: Event): void {
    ev.preventDefault();
    document.getElementById('sevkler')?.scrollIntoView?.({ block: 'start' });
    document.querySelector<HTMLElement>('#sevkler button.btn-primary')?.focus();
  }

  protected open(kind: ReplDialog): void {
    const r = this.req();
    this.attempt = null;
    this.dialogError.set(null);
    this.fieldError.set(null);
    this.qtyText.set(kind === 'ship' ? toInput(r?.reserved ?? '') : toInput(r?.quantity ?? ''));
    this.reasonText.set('');
    this.dialog.set(kind);
  }

  protected fillMax(): void {
    this.qtyText.set(toInput(this.req()?.reserved ?? ''));
    this.fieldError.set(null);
  }

  private focusSoon(id: string): void {
    setTimeout(() => document.getElementById(id)?.focus());
  }

  protected async confirm(): Promise<void> {
    const kind = this.dialog();
    if (!kind || this.busy()) return;
    this.fieldError.set(null);
    this.dialogError.set(null);
    if (kind === 'start') return this.fulfil('start', '', (k) => this.api.prepareReplenishmentRequest(this.id(), this.etag, k));
    if (kind === 'ship') {
      const p = this.shipParsed();
      if (p.error) { this.fieldError.set(p.error); this.focusSoon('q-in'); return; }
      const q = p.value!;
      return this.fulfil('ship', q, (k) => this.api.createReplenishmentShipment(this.id(), q, this.etag, k));
    }
    if (kind === 'edit') {
      const p = this.parsed();
      if (p.error || this.unchanged()) { this.fieldError.set(p.error ?? 'Miktar değişmedi.'); this.focusSoon('q-in'); return; }
    } else if (this.reasonError()) {
      this.fieldError.set(this.reasonError());
      this.focusSoon('r-in');
      return;
    }
    if (kind === 'remainder') {
      const reason = this.reasonText().trim();
      return this.fulfil('remainder', reason, (k) => this.api.cancelReplenishmentRemainder(this.id(), reason, this.etag, k));
    }
    if (kind === 'hold') {
      const reason = this.reasonText().trim();
      return this.fulfil('hold', reason, (k) => this.api.holdReplenishmentRequest(this.id(), reason, this.etag, k));
    }
    this.busy.set(kind);
    try {
      const id = this.id();
      const r = kind === 'edit'
        ? await this.api.changeReplenishmentQuantity(id, this.parsed().value!, this.etag)
        : await this.api.cancelReplenishmentRequest(id, this.reasonText().trim(), this.etag);
      this.req.set(r.value);
      this.etag = r.etag;
      this.notice.set(null);
      this.dialog.set(null);
      this.flash({ cls: 'alert-ok', text: kind === 'edit' ? `Miktar ${formatQuantity(r.value.quantity)} ${r.value.unit.code} olarak güncellendi.` : 'Talep iptal edildi.' });
      this.focusSoon('r-h1');
    } catch (e) {
      await this.explain(e, kind);
    } finally {
      this.busy.set(null);
    }
  }

  /** Prepare without a dialog (Hazırla from ON_HOLD, Rezervi tamamla). */
  protected prepare(): Promise<void> {
    return this.fulfil('prepare', '', (k) => this.api.prepareReplenishmentRequest(this.id(), this.etag, k));
  }

  private async fulfil(action: FulfilAction, body: string, call: (key: string) => Promise<{ value: ReplenishmentRequest; etag: string }>): Promise<void> {
    if (this.busy()) return;
    const before = this.req()!;
    const sentEtag = this.etag;
    this.attempt = keyFor(this.attempt, action, sentEtag, body);
    this.flashMsg.set(null);
    this.fulfilNotice.set(null);
    this.busy.set(action);
    try {
      const r = await call(this.attempt.key);
      this.attempt = null;
      this.req.set(r.value);
      this.etag = r.etag;
      this.notice.set(null);
      this.dialog.set(null);
      this.afterSuccess(action, before, r.value, r.etag === sentEtag);
      this.focusSoon('r-h1');
    } catch (e) {
      // 503 and network doubt keep the key so the retry cannot double-apply (W09 4.3)
      if (e instanceof ApiError && e.status !== 503 && e.code !== 'SERVICE_BUSY') this.attempt = null;
      await this.explain(e, action);
    } finally {
      this.busy.set(null);
    }
  }

  private afterSuccess(action: FulfilAction, before: ReplenishmentRequest, now: ReplenishmentRequest, noOp: boolean): void {
    const u = now.unit.code;
    if (action === 'hold') return this.flash({ cls: 'alert-ok', text: 'Talep beklemeye alındı.' });
    if (action === 'remainder') {
      const n = `${formatQuantity(now.cancelled)} ${u}`;
      return this.flash({ cls: 'alert-ok', text: now.status === 'CANCELLED' ? 'Talep iptal edildi.' : now.status === 'COMPLETED' ? `${n} kalan iptal edildi. Talep tamamlandı.` : `${n} kalan iptal edildi. Yoldaki sevkler bekleniyor.` });
    }
    if (action === 'ship') {
      const last = now.shipments[now.shipments.length - 1];
      this.flashHighlight(last?.shipmentId ?? null);
      return this.flash({ cls: 'alert-ok', text: last ? `${formatQuantity(last.quantity)} ${u} sevk edildi. Sevk #${last.shipmentId}.` : 'Sevk edildi.' });
    }
    if (noOp) return this.flash({ cls: 'alert-info', text: 'Tamamı zaten ayrılmış.' });
    const reserved = `${formatQuantity(now.reserved)} ${u}`;
    if (before.status === 'CREATED' && now.status === 'ON_HOLD') {
      return this.flash({ cls: 'alert-warn', text: 'Depoda ayrılabilir stok yok; talep beklemeye alındı. Depoya stok girince Hazırla ile devam edin.' }, true);
    }
    if ((toMillis(now.reserved) ?? 0n) < (toMillis(now.remaining) ?? 0n)) {
      return this.flash({ cls: 'alert-warn', text: `${reserved} ayrıldı. İstenen miktarın tamamı için depo stoğu yetmedi.` }, true);
    }
    this.flash({ cls: 'alert-ok', text: `${reserved} ayrıldı, sevke hazır.` });
  }

  private flashHighlight(id: number | null): void {
    this.highlight.set(id);
    clearTimeout(this.hlTimer);
    this.hlTimer = setTimeout(() => this.highlight.set(null), 1500);
  }

  protected goShipment(ev: Event, id: number): void {
    ev.preventDefault();
    document.getElementById('sevk-' + id)?.scrollIntoView?.({ block: 'center' });
    this.flashHighlight(id);
  }

  private flash(n: Notice, persistent = false): void {
    this.flashMsg.set(n);
    clearTimeout(this.timer);
    if (!persistent) this.timer = setTimeout(() => this.flashMsg.set(null), 6000);
  }

  private async explain(e: unknown, kind: Action): Promise<void> {
    const code = e instanceof ApiError ? e.code : undefined;
    const status = e instanceof ApiError ? e.status : 0;
    const inDialog = this.dialog() !== null;
    const put = (n: Notice) => (inDialog ? this.dialogError.set(n) : this.fulfilNotice.set(n));
    const fulfilKind = kind === 'start' || kind === 'prepare' || kind === 'hold' || kind === 'ship' || kind === 'remainder';
    const reload = async (n: () => Notice) => { this.dialog.set(null); await this.fetch(); this.notice.set(n()); };
    const closed = () => ['COMPLETED', 'CANCELLED'].includes(this.req()?.status ?? '');
    if (code === 'STALE_VERSION' || status === 412 || status === 428) {
      await reload(() => ({ cls: 'alert-warn', text: 'Talep siz işlem yaparken değişti. Güncel hali yüklendi; kontrol edip tekrar deneyin.' }));
    } else if (code === 'REQUEST_LOCKED') {
      await reload(() => ({ cls: 'alert-info', text: 'Depo hazırlığı başladı; talep artık değiştirilemez.' }));
    } else if (code === 'INVALID_STATE_TRANSITION') {
      await reload(() => {
        const s = this.req() ? replStatusLabel(this.req()!.status) : '';
        return closed() ? { cls: 'alert-info', text: `Bu talep zaten kapanmış: ${s}.` } : { cls: 'alert-info', text: `Talebin durumu değişti: ${s}. Güncel hali gösteriliyor.` };
      });
    } else if (code === 'INSUFFICIENT_STOCK') {
      this.dialog.set(null);
      this.fulfilNotice.set({ cls: 'alert-warn', text: 'Depoda ayrılabilecek stok yok. Depoya stok girdikten sonra tekrar deneyin.', stockLink: true });
    } else if (code === 'QUANTITY_EXCEEDS_RESERVED') {
      const r = this.req();
      this.fieldError.set(`En çok ${formatQuantity(r?.reserved ?? '')} ${r?.unit.code ?? ''} sevk edilebilir.`);
      this.focusSoon('q-in');
    } else if (code === 'FRACTION_NOT_ALLOWED') {
      this.fieldError.set('Bu birimde ondalık miktar girilemez.');
    } else if (code === 'IDEMPOTENCY_KEY_REUSED') {
      put({ cls: 'alert-warn', text: 'İstek yenilenemedi, bir kez daha deneyin.' });
    } else if (code === 'VALIDATION_FAILED') {
      const f = describeFailure(e).fieldErrors;
      const key = kind === 'edit' || kind === 'ship' ? 'quantity' : 'reason';
      const msg = Object.entries(f).find(([k]) => k.toLowerCase() === key)?.[1]?.[0];
      this.fieldError.set(msg ?? (key === 'quantity' ? 'Geçerli bir miktar yazın.' : kind === 'hold' ? 'Bekleme nedenini yazın.' : 'İptal nedenini yazın.'));
      if (!inDialog) this.fulfilNotice.set({ cls: 'alert-error', text: this.fieldError()! });
    } else if (code === 'FORBIDDEN' || status === 403) {
      this.dialog.set(null);
      this.forbiddenNow.set(true);
      this.notice.set({ cls: 'alert-error', text: 'Bu işlem için yetkiniz yok.' });
    } else if (status === 404) {
      this.dialog.set(null);
      this.failure.set(describeFailure(e));
      this.state.set('error');
    } else if (status === 503 || code === 'SERVICE_BUSY') {
      put({ cls: 'alert-error', text: fulfilKind ? 'Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.' : 'Sistem meşgul, tekrar deneyin.' });
    } else if (describeFailure(e).kind === 'network') {
      put(fulfilKind
        ? { cls: 'alert-warn', text: `Bağlantı koptu. ${kind === 'ship' ? 'Sevkin' : 'İşlemin'} kaydedilip kaydedilmediği belli değil; aynı düğmeyle tekrar deneyin, çift ${kind === 'ship' ? 'sevk' : 'işlem'} oluşmaz.` }
        : { cls: 'alert-error', text: 'Sistem meşgul, tekrar deneyin.' });
    } else {
      put({ cls: 'alert-error', text: describeFailure(e).message });
    }
  }
}
