import { Component, ElementRef, computed, inject, signal, viewChild, effect } from '@angular/core';
import { RouterLink } from '@angular/router';
import { IonContent } from '@ionic/angular';
import { ApiClient, ApiError, CountLocationCode, NetworkError, ProductVariantDetail, StockCount, StockCountReason, newIdempotencyKey, parseVariantId } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { formatQty } from '../core/format';
import { SessionService } from '../core/session.service';
import { ConnectivityService } from '../core/connectivity';
import { deltaText, parseQuantityInput } from '../requests/status';
import { IconComponent, IconName } from '../shared/icon';
import { KeypadComponent } from '../shared/keypad';
import { PendingCount, PendingCountStore } from './pending-count';

interface Notice { cls: 'banner-warn' | 'banner-info' | 'banner-error'; text: string }

export const COUNT_STATUS_TEXT: Record<string, string> = { SUBMITTED: 'Onay bekliyor', APPROVED: 'Onaylandı', REJECTED: 'Reddedildi', CANCELLED: 'İptal edildi' };
export const countStatusText = (s: string): string => COUNT_STATUS_TEXT[s] ?? s;
/** SUBMITTED is info blue with a clock, never green: a count does not change stock (design section 8). */
const COUNT_TONE: Record<string, [string, IconName]> = { SUBMITTED: ['info', 'clock'], APPROVED: ['ok', 'check'], REJECTED: ['err', 'x'], CANCELLED: ['off', 'x'] };
export const countTone = (s: string): [string, IconName] => COUNT_TONE[s] ?? ['off', 'info'];
export const REASONS: readonly { code: StockCountReason; label: string }[] = [
  { code: 'COUNT', label: 'Sayım' }, { code: 'DAMAGE', label: 'Hasar' }, { code: 'LOSS', label: 'Kayıp' }, { code: 'ENTRY_ERROR', label: 'Giriş hatası' }, { code: 'OTHER', label: 'Diğer' },
];
export const NOTE_MAX = 500;

/** M07 new count (one line). Key + line are persisted BEFORE the POST and resent unchanged until an outcome is known (ADR-052). A count never changes stock. */
@Component({
  selector: 'app-count',
  imports: [RouterLink, IonContent, IconComponent, KeypadComponent],
  templateUrl: './count.html',
  host: { class: 'pg kpg' },
})
export class CountComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  /** Write actions are disabled while the server is unreachable (product decision 2026-11-28). */
  protected readonly offline = inject(ConnectivityService).offline;
  private readonly store = inject(PendingCountStore);

  protected readonly reasons = REASONS;
  protected readonly noteMax = NOTE_MAX;
  protected readonly formatQty = formatQty;
  protected readonly countStatusText = countStatusText;
  protected readonly deltaText = deltaText;

  protected readonly location = signal<CountLocationCode>(this.session.currentUser()?.permissions.includes('Stock.Count.Shelf') ? 'SHELF_AREA' : 'WAREHOUSE');
  protected readonly idDraft = signal('');
  protected readonly variant = signal<ProductVariantDetail | null>(null);
  protected readonly readAt = signal<Date | null>(null);
  protected readonly lookupError = signal<{ kind: FailureKind; message: string } | null>(null);
  protected readonly qtyDraft = signal('');
  protected readonly reason = signal<StockCountReason>('COUNT');
  protected readonly noteDraft = signal('');
  /** The note row is collapsed until asked for (device review item 1); a required or filled note is always shown. */
  protected readonly noteOpen = signal(false);
  protected readonly notice = signal<Notice | null>(null);
  protected readonly busy = signal(false);
  protected readonly discardAsk = signal(false);
  /** Reading the stored record failed: submit stays blocked so a new key is never minted over an unresolved record. */
  protected readonly recordUnreadable = signal(false);
  protected readonly unknown = signal<PendingCount | null>(null);
  protected readonly result = signal<StockCount | null>(null);
  private readonly serverError = signal<string | null>(null);

  /** Read from the variant detail BEFORE entry; never computed. */
  protected readonly systemQty = computed(() => {
    const v = this.variant();
    return v ? (this.location() === 'SHELF_AREA' ? v.stock.shelf.onHand : v.stock.warehouse.onHand) : null;
  });
  protected readonly parsed = computed(() => parseQuantityInput(this.qtyDraft(), true));
  protected readonly qtyError = computed<string | null>(() => {
    const v = this.variant();
    if (!v || this.qtyDraft().trim() === '') return null;
    const q = this.parsed();
    if (q === null) return 'Geçerli bir miktar yazın. Ondalık için virgül kullanın, binlik ayracı yazmayın.';
    if (!v.unit.allowsFractionalQuantity && !q.endsWith('.000')) return 'Bu birimde ondalık miktar girilemez.';
    return null;
  });
  protected readonly note = computed(() => this.noteDraft().trim());
  protected readonly noteShown = computed(() => this.noteOpen() || this.noteDraft() !== '' || this.reason() === 'OTHER');
  protected readonly noteError = computed<string | null>(() =>
    this.note().length > NOTE_MAX ? `Not en fazla ${NOTE_MAX} karakter olabilir.` : this.reason() === 'OTHER' && this.note() === '' ? 'Neden "Diğer" ise not yazmalısınız.' : null,
  );
  protected readonly fieldError = computed(() => this.qtyError() ?? this.serverError());
  /** Preview only; the stored difference comes from the server's systemQuantity. */
  protected readonly diff = computed(() => {
    const q = this.parsed();
    const sys = this.systemQty();
    return q !== null && sys !== null && this.qtyError() === null ? deltaText(q, sys) : null;
  });
  protected readonly valid = computed(() => !!this.variant() && this.parsed() !== null && this.qtyError() === null && this.noteError() === null);

  /** Result heading gets focus when the result appears (screen readers announce the outcome). */
  private readonly resultTitle = viewChild<ElementRef<HTMLElement>>('resultTitle');

  constructor() {
    effect(() => this.resultTitle()?.nativeElement.focus());
    void this.store.get(this.userId).then(
      (rec) => rec && this.lock(rec),
      () => {
        this.recordUnreadable.set(true);
        this.notice.set({ cls: 'banner-error', text: 'Cihaz kaydı okunamadı; sayım gönderilemez. Uygulamayı yeniden açın.' });
      },
    );
  }

  private get userId(): string | undefined {
    return this.session.currentUser()?.userId;
  }

  protected canCount(l: CountLocationCode): boolean {
    return !!this.session.currentUser()?.permissions.includes(l === 'SHELF_AREA' ? 'Stock.Count.Shelf' : 'Stock.Count.Warehouse');
  }

  protected canWrite(): boolean {
    const p = this.session.currentUser()?.permissions ?? [];
    return p.includes('Stock.Count.Shelf') || p.includes('Stock.Count.Warehouse');
  }

  protected readonly placeText = (l: CountLocationCode): string => (l === 'SHELF_AREA' ? 'Raf alanı' : 'Depo');

  protected on(sig: { set(v: string): void }, value: string): void {
    sig.set(value);
    this.serverError.set(null);
  }

  protected setLocation(l: CountLocationCode): void {
    if (!this.busy() && !this.unknown()) this.location.set(l);
  }

  protected setReason(r: StockCountReason): void {
    if (!this.busy() && !this.unknown()) this.reason.set(r);
  }

  protected async lookup(): Promise<void> {
    const id = parseVariantId(this.idDraft());
    if (this.busy() || this.unknown()) return;
    this.variant.set(null);
    this.qtyDraft.set('');
    this.lookupError.set(null);
    if (id === null) return void this.lookupError.set({ kind: 'validation', message: 'Geçerli bir Varyant No yazın (yalnızca rakam).' });
    this.busy.set(true);
    try {
      this.variant.set(await this.api.getVariant(id));
      this.readAt.set(new Date());
    } catch (e) {
      const f = describeFailure(e);
      this.lookupError.set({ kind: f.kind, message: f.message });
      if (f.kind === 'unauthenticated') this.session.expire();
    } finally {
      this.busy.set(false);
    }
  }

  /** Back to the product step; the place stays. */
  protected change(): void {
    if (this.busy() || this.unknown()) return;
    this.variant.set(null);
    this.qtyDraft.set('');
    this.serverError.set(null);
  }

  /**
   * "Sıradaki ürünü say" (ADR-053, client only): a fresh count on the same place. This screen is already /sayim/yeni,
   * and a same-URL navigation does not recreate it, so the place is kept by resetting in place.
   */
  protected nextCount(): void {
    if (this.busy()) return;
    this.result.set(null);
    this.notice.set(null);
    this.change();
    this.idDraft.set('');
    this.lookupError.set(null);
    this.readAt.set(null);
    this.reason.set('COUNT');
    this.noteDraft.set('');
    this.noteOpen.set(false);
  }

  private lock(rec: PendingCount): void {
    this.unknown.set(rec);
    this.location.set(rec.line.location);
    this.reason.set(rec.line.reason);
  }

  /** A failing storage delete must never change a known outcome; the 24 h purge removes it later. */
  private async forget(userId: string): Promise<void> {
    try {
      await this.store.remove(userId);
    } catch {
      // ignored on purpose
    }
  }

  protected submit(): Promise<void> {
    return this.send(null);
  }

  protected resend(): Promise<void> {
    return this.send(this.unknown());
  }

  /** Same-key resend is authoritative (the server replays the first result); the scan below only informs. */
  protected async checkStatus(): Promise<void> {
    const rec = this.unknown();
    if (this.busy() || !rec) return;
    await this.send(rec);
    if (this.unknown()) await this.scanHint(rec);
  }

  private async send(existing: PendingCount | null): Promise<void> {
    const v = this.variant();
    const userId = this.userId;
    if (this.busy() || this.offline() || !userId || !this.canWrite() || (!existing && this.recordUnreadable())) return;
    this.busy.set(true); // synchronous guard against double taps
    try {
      this.notice.set(null);
      let rec = existing;
      if (!rec) {
        let open: PendingCount | null;
        try {
          open = this.unknown() ?? (await this.store.get(userId));
        } catch {
          this.recordUnreadable.set(true);
          return void this.notice.set({ cls: 'banner-error', text: 'Cihaz kaydı okunamadı; sayım gönderilemez.' });
        }
        if (open) {
          this.lock(open);
          return void this.notice.set({ cls: 'banner-warn', text: 'Sonucu bilinmeyen bir sayım var. Önce "Tekrar dene" veya "Durumu kontrol et" kullanın.' });
        }
        const q = this.parsed();
        if (!v || q === null || !this.valid()) return;
        const note = this.note();
        rec = {
          v: 1, userId, key: newIdempotencyKey(), sku: v.sku, createdAt: Date.now(),
          line: { variantId: v.variantId, location: this.location(), countedQuantity: q, reason: this.reason(), ...(note ? { note } : {}) },
        };
        try {
          await this.store.put(rec); // the POST must never leave before the record is durable
        } catch {
          return void this.notice.set({ cls: 'banner-error', text: 'Cihaz kaydı yazılamadı; güvenli olmadığı için sayım gönderilmedi.' });
        }
      }
      try {
        const created = await this.api.createStockCount([rec.line], rec.key);
        this.unknown.set(null);
        this.result.set(created.value);
        await this.forget(userId);
      } catch (e) {
        if (e instanceof NetworkError) {
          // No connection (or 5 s timeout): cancelled, never resent later. A count that did reach the server makes a
          // resubmit fail with COUNT_PENDING, so no duplicate count.
          await this.forget(userId);
          this.unknown.set(null);
          this.notice.set({ cls: 'banner-error', text: 'Sunucuya ulaşılamadı; sayım iptal edildi. Bağlantı gelince yeniden gönderin.' });
        } else await this.explain(e, rec, !!existing);
      }
    } finally {
      this.busy.set(false);
    }
  }

  private async explain(e: unknown, rec: PendingCount, resend: boolean): Promise<void> {
    const status = e instanceof ApiError ? e.status : 0;
    // Only definite rejections delete the record; 5xx, 401, 408, 412, 413, 422, 429, network, timeout stay locked.
    // On a resend 400/403/415 run BEFORE the idempotency check, so after a lost success they prove nothing: keep the record.
    const definite = resend ? [404, 409, 428] : [400, 403, 404, 409, 415, 428];
    if (!definite.includes(status)) {
      this.lock(rec);
      const text = resend && [400, 403, 415].includes(status)
        ? 'Sayım kaydedilmiş olabilir, listeyi kontrol edin. Sunucu bu denemeyi reddetti: ' + describeFailure(e).message
        : 'Yanıt alınamadı veya işlem tamamlanamadı: sayım kaydedilmiş olabilir. "Tekrar dene" aynı işlemi güvenle yineler.';
      this.notice.set({ cls: 'banner-warn', text });
      if (status === 401) this.session.expire();
      return;
    }
    await this.forget(rec.userId);
    this.unknown.set(null);
    const code = e instanceof ApiError ? e.code : undefined;
    if (code === 'COUNT_PENDING') this.notice.set({ cls: 'banner-error', text: 'Bu ürün ve yer için onay bekleyen bir sayım zaten var.' });
    else if (code === 'IDEMPOTENCY_KEY_REUSED') this.notice.set({ cls: 'banner-error', text: 'Bu işlem anahtarı farklı bir sayımla kullanılmış. Sayımı yeniden başlatın.' });
    else if (code === 'FRACTION_NOT_ALLOWED') this.serverError.set('Bu birimde ondalık miktar girilemez.');
    else this.notice.set({ cls: 'banner-error', text: describeFailure(e).message }); // 403 FORBIDDEN is shown as the server says it
  }

  /** Informational only: a similar recent own count may be this one or an earlier cancelled one, so it never settles or deletes the record. */
  private async scanHint(rec: PendingCount): Promise<void> {
    this.busy.set(true);
    try {
      const page = await this.api.listStockCounts({ createdBy: 'me', pageSize: 20, sort: '-createdAt' });
      const mine = page.items.filter((c) => c.createdBy.userId === rec.userId && Date.parse(c.createdAt) >= rec.createdAt - 5 * 60_000);
      for (const item of mine) {
        const { value } = await this.api.getStockCount(item.stockCountId);
        const l = rec.line;
        if (value.lines.some((x) => x.variantId === l.variantId && x.location === l.location && x.countedQuantity === l.countedQuantity)) {
          return void this.notice.set({ cls: 'banner-info', text: `Benzer bir sayım görünüyor (Sayım ${value.stockCountId}, ${countStatusText(value.status)}); bu işlem olmayabilir. Kayıt silinmedi.` });
        }
      }
    } catch {
      // The hint is optional.
    } finally {
      this.busy.set(false);
    }
  }

  protected async discard(): Promise<void> {
    const rec = this.unknown();
    if (this.busy() || !rec) return;
    this.busy.set(true);
    try {
      await this.store.remove(rec.userId);
    } catch {
      this.busy.set(false);
      return void this.notice.set({ cls: 'banner-error', text: 'Kayıt silinemedi; işlem kilitli kalır. Tekrar deneyin.' });
    }
    this.busy.set(false);
    this.unknown.set(null);
    this.discardAsk.set(false);
    this.notice.set({ cls: 'banner-warn', text: 'Bekleyen sayım bırakıldı. Durumunu sayım listesinden kontrol edin.' });
  }
}
