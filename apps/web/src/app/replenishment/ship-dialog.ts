import { Component, OnDestroy, computed, inject, input, output, signal } from '@angular/core';
import { ApiClient, ApiError, ReplenishmentShipmentDetail } from '@yapi/shared-client';
import { describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';
import { ModalDirective } from '../stock/modal.directive';
import { Attempt, MAX_REASON, Notice, keyFor, parseReceiveQuantity, shipStatusView } from './repl-common';

export type ShipDialogMode = 'receive' | 'resolve';
/** What the parent does when the dialog ends: close, reload from the server, show the notice. */
export interface ShipOutcome { notice: Notice | null; persistent?: boolean; reload: boolean; forbidden?: boolean; highlight?: number; problem?: boolean }

export const RESOLVE_PRESETS = ['Sayım hatası düzeltildi', 'Ürün hasarlı, depoya iade', 'Kayıp, zayi yazıldı'];

/** W10 6.1 Teslim al and 6.2 Farkı çöz. Server decides; this only prechecks and explains. One Idempotency-Key per attempt. */
@Component({ selector: 'app-ship-dialog', imports: [ModalDirective], templateUrl: './ship-dialog.html' })
export class ShipmentDialogComponent implements OnDestroy {
  private readonly api = inject(ApiClient);
  private attempt: Attempt | null = null;
  private timer: ReturnType<typeof setTimeout> | undefined;

  readonly shipment = input.required<ReplenishmentShipmentDetail>();
  readonly mode = input.required<ShipDialogMode>();
  readonly finished = output<ShipOutcome | null>();

  protected readonly formatQuantity = formatQuantity;
  protected readonly formatDateTime = formatDateTime;
  protected readonly maxReason = MAX_REASON;
  protected readonly presets = RESOLVE_PRESETS;
  protected readonly qtyText = signal('');
  /** Debounced copy for the aria-live consequence panel (300 ms). */
  protected readonly shownText = signal('');
  protected readonly zeroOk = signal(false);
  protected readonly resolution = signal<'RETURN_TO_WAREHOUSE' | 'WRITE_OFF' | null>(null);
  protected readonly reasonText = signal('');
  protected readonly busy = signal(false);
  protected readonly fieldError = signal<string | null>(null);
  protected readonly dialogError = signal<Notice | null>(null);
  protected readonly hint = signal(false);

  private readonly shippedM = computed(() => toMillis(this.shipment().quantity) ?? 0n);
  protected readonly unit = computed(() => this.shipment().unit.code);
  private readonly parsed = computed(() => parseReceiveQuantity(this.qtyText(), this.shipment().unit.allowsFractionalQuantity, this.shippedM(), this.unit()));
  protected readonly qtyError = computed(() => (this.qtyText().trim() === '' ? null : this.parsed().error));
  /** empty | full | short | zero | invalid: from the typed value (immediate), the panel uses the debounced one. */
  private kindOf(text: string): 'empty' | 'full' | 'short' | 'zero' | 'invalid' {
    if (text.trim() === '') return 'empty';
    const p = parseReceiveQuantity(text, this.shipment().unit.allowsFractionalQuantity, this.shippedM(), this.unit());
    if (p.value === null) return 'invalid';
    const m = toMillis(p.value)!;
    return m === this.shippedM() ? 'full' : m === 0n ? 'zero' : 'short';
  }
  protected readonly state = computed(() => this.kindOf(this.qtyText()));
  protected readonly panel = computed(() => {
    const text = this.shownText();
    const k = this.kindOf(text);
    if (k === 'empty' || k === 'invalid') return null;
    const q = toMillis(parseReceiveQuantity(text, this.shipment().unit.allowsFractionalQuantity, this.shippedM(), this.unit()).value!)!;
    const f = (m: bigint) => `${formatQuantity(millisToCanonical(m))} ${this.unit()}`;
    if (k === 'full') return { cls: 'alert-ok', head: '', text: `Tamamı geldi. Raf stoğu ${f(q)} artar.` };
    if (k === 'zero') return { cls: 'alert-warn', head: 'Hiçbiri gelmedi.', text: ` Raf stoğu artmaz. ${f(this.shippedM())} fark olarak yönetici onayına gider.` };
    return { cls: 'alert-warn', head: `${f(this.shippedM() - q)} eksik.`, text: ` Raf stoğu ${f(q)} artar. Fark yönetici onayına gider; onaylanana kadar bu miktar Yolda stoğunda bekler.` };
  });
  protected readonly submitLabel = computed(() => {
    const s = this.state();
    if (this.busy()) return 'Kaydediliyor…';
    return s === 'short' ? 'Eksik olarak teslim al' : s === 'zero' ? 'Hiç gelmedi olarak kaydet' : 'Teslim al';
  });
  protected readonly blocked = computed(() => this.mode() === 'receive' && this.state() === 'zero' && !this.zeroOk());
  protected readonly reasonError = computed(() => (this.reasonText().trim() ? null : 'Çözüm nedenini yazın.'));
  protected readonly resolveBusyLabel = computed(() => (this.busy() ? 'Kaydediliyor…' : this.resolution() === 'WRITE_OFF' ? 'Zayi yaz' : 'Çöz'));
  protected readonly choices = computed(() => {
    const d = `${formatQuantity(this.shipment().discrepancyQuantity ?? '0')} ${this.unit()}`;
    return [
      { value: 'RETURN_TO_WAREHOUSE' as const, title: 'Depoya iade', text: `${d} depo stoğuna geri döner.` },
      { value: 'WRITE_OFF' as const, title: 'Zayi yaz', text: `${d} stoktan düşülür; geri alınamaz.` },
    ];
  });
  protected readonly status = shipStatusView;

  ngOnDestroy(): void {
    clearTimeout(this.timer);
  }

  protected onQty(v: string): void {
    this.qtyText.set(v);
    this.fieldError.set(null);
    this.zeroOk.set(false);
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.shownText.set(v), 300);
  }

  protected fill(v: string): void {
    this.onQty(v);
    clearTimeout(this.timer);
    this.shownText.set(v);
    this.focus('c-in');
  }

  private focus(id: string): void {
    setTimeout(() => document.getElementById(id)?.focus());
  }

  protected async submit(): Promise<void> {
    if (this.busy()) return;
    this.dialogError.set(null);
    this.fieldError.set(null);
    const s = this.shipment();
    if (this.mode() === 'receive') {
      const p = this.parsed();
      if (p.value === null) { this.fieldError.set(p.error); this.focus('c-in'); return; }
      if (this.blocked()) { this.hint.set(true); this.focus('c-zero'); return; }
      const v = p.value;
      return this.run('receive', v, () => this.api.receiveReplenishmentShipment(s.shipmentId, v, s.etag, this.attempt!.key));
    }
    const res = this.resolution();
    if (!res) { this.fieldError.set('Bir çözüm seçin.'); this.focus('res-0'); return; }
    if (this.reasonError()) { this.fieldError.set(this.reasonError()); this.focus('r-in'); return; }
    const reason = this.reasonText().trim();
    return this.run('resolve', `${res}|${reason}`, () => this.api.resolveReplenishmentShipment(s.shipmentId, res, reason, s.etag, this.attempt!.key));
  }

  private async run(action: ShipDialogMode, body: string, call: () => Promise<{ value: ReplenishmentShipmentDetail; etag: string }>): Promise<void> {
    this.attempt = keyFor(this.attempt, action, this.shipment().etag, body);
    this.busy.set(true);
    try {
      const r = await call();
      this.attempt = null;
      this.finished.emit(this.success(action, r.value));
    } catch (e) {
      // 503 and network doubt keep the key; every definitive answer drops it (W09 4.3)
      if (e instanceof ApiError && e.status !== 503 && e.code !== 'SERVICE_BUSY') this.attempt = null;
      const out = await this.explain(e, action);
      if (out) this.finished.emit(out);
    } finally {
      this.busy.set(false);
    }
  }

  /** Copy comes from the response status, never from the typed number. */
  private success(action: ShipDialogMode, now: ReplenishmentShipmentDetail): ShipOutcome {
    const u = now.unit.code;
    const q = (v: string | null) => `${formatQuantity(v ?? '0')} ${u}`;
    const highlight = now.shipmentId;
    if (action === 'resolve') {
      const text = now.resolution === 'WRITE_OFF' ? `${q(now.discrepancyQuantity)} zayi yazıldı.` : `${q(now.discrepancyQuantity)} depoya iade edildi.`;
      return { notice: { cls: 'alert-ok', text }, reload: true, highlight };
    }
    if (now.status === 'DISCREPANCY') {
      const zero = (toMillis(now.receivedQuantity ?? '0') ?? 0n) === 0n;
      const text = zero
        ? `Hiçbir ürün teslim alınmadı. ${q(now.quantity)} fark yönetici onayına gönderildi.`
        : `${q(now.receivedQuantity)} teslim alındı, ${q(now.discrepancyQuantity)} eksik. Fark yönetici onayına gönderildi.`;
      return { notice: { cls: 'alert-warn', text }, persistent: true, reload: true, highlight };
    }
    return { notice: { cls: 'alert-ok', text: `${q(now.receivedQuantity)} teslim alındı. Raf stoğu güncellendi.` }, reload: true, highlight };
  }

  /** Returns an outcome when the dialog must end; null keeps it open with the message shown inside. */
  private async explain(e: unknown, action: ShipDialogMode): Promise<ShipOutcome | null> {
    const code = e instanceof ApiError ? e.code : undefined;
    const status = e instanceof ApiError ? e.status : 0;
    const s = this.shipment();
    const stay = (n: Notice) => { this.dialogError.set(n); return null; };
    if (code === 'STALE_VERSION' || status === 412 || status === 428) {
      return { notice: { cls: 'alert-warn', text: 'Sevk siz işlem yaparken değişti. Güncel hali yüklendi; kontrol edip tekrar deneyin.' }, reload: true, problem: true };
    }
    if (code === 'INVALID_STATE_TRANSITION') {
      let label = '';
      try { label = shipStatusView((await this.api.getReplenishmentShipment(s.shipmentId)).value.status).label; } catch { /* label is optional */ }
      return { notice: { cls: 'alert-info', text: `Sevkin durumu değişti${label ? ': ' + label : ''}. Güncel hali gösteriliyor.` }, reload: true, problem: true };
    }
    if (code === 'QUANTITY_EXCEEDS_SHIPPED') {
      this.fieldError.set(`Sevk edilenden fazla girilemez. En çok ${formatQuantity(s.quantity)} ${this.unit()}.`);
      this.focus('c-in');
      return null;
    }
    if (code === 'FRACTION_NOT_ALLOWED') { this.fieldError.set('Bu birimde ondalık miktar girilemez.'); this.focus('c-in'); return null; }
    if (code === 'IDEMPOTENCY_KEY_REUSED') return stay({ cls: 'alert-warn', text: 'İstek yenilenemedi, bir kez daha deneyin.' });
    if (code === 'VALIDATION_FAILED') {
      const f = describeFailure(e).fieldErrors;
      const key = action === 'receive' ? 'receivedquantity' : null;
      const pick = (...ks: string[]) => Object.entries(f).find(([k]) => ks.includes(k.toLowerCase()))?.[1]?.[0];
      this.fieldError.set((key ? pick(key) : pick('resolution', 'reason')) ?? (action === 'receive' ? 'Geçerli bir miktar yazın.' : 'Çözüm nedenini yazın.'));
      return null;
    }
    if (code === 'FORBIDDEN' || status === 403) return { notice: { cls: 'alert-error', text: 'Bu işlem için yetkiniz yok.' }, reload: false, forbidden: true, problem: true };
    if (status === 404) return { notice: { cls: 'alert-info', text: 'Bu sevk bulunamadı. Liste yenilendi.' }, reload: true, problem: true };
    if (status === 503 || code === 'SERVICE_BUSY') return stay({ cls: 'alert-error', text: 'Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.' });
    if (describeFailure(e).kind === 'network') {
      return stay({ cls: 'alert-warn', text: 'Bağlantı koptu. İşlemin kaydedilip kaydedilmediği belli değil; aynı düğmeyle tekrar deneyin, çift kayıt oluşmaz.' });
    }
    if (status === 500 || code === 'INTERNAL_ERROR') return stay({ cls: 'alert-error', text: 'Beklenmeyen bir hata oluştu. Hiçbir şey kaydedilmedi; yeniden deneyin ya da yöneticiye bildirin.' });
    return stay({ cls: 'alert-error', text: describeFailure(e).message });
  }

  protected onResKey(ev: KeyboardEvent): void {
    if (!['ArrowRight', 'ArrowLeft', 'ArrowUp', 'ArrowDown'].includes(ev.key)) return;
    ev.preventDefault();
    const next = this.resolution() === 'WRITE_OFF' ? 'RETURN_TO_WAREHOUSE' : 'WRITE_OFF';
    this.resolution.set(next);
    this.fieldError.set(null);
    this.focus(next === 'WRITE_OFF' ? 'res-1' : 'res-0');
  }
}
