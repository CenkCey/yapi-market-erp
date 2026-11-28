import { Component, computed, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { ApiClient, ApiError, CountLocationCode, StockCountLineInput, StockCountReason, UnitSummary, newIdempotencyKey, parseVariantId } from '@yapi/shared-client';
import { describeFailure } from '../core/error-messages';
import { SessionService } from '../core/session.service';
import { variantIdFromDetail } from '../sales/sales-basket';
import { COUNT_LOCATION_LABEL, COUNT_REASON_LABEL, MAX_COUNT_LINES, MAX_NOTE, parseCountQuantity } from './count-common';

export interface CountEntryLine {
  id: string;
  variantId: number;
  sku: string;
  name: string;
  unit: UnitSummary;
  isActive: boolean;
  location: CountLocationCode;
  qtyText: string;
  reason: StockCountReason;
  note: string;
  noteOpen: boolean;
  error: string | null;
  noteError: string | null;
}

const REASONS = Object.keys(COUNT_REASON_LABEL) as StockCountReason[];

/** `/stok/sayim/yeni`: blind count entry (system stock is never shown). Backend is authoritative for every rule. */
@Component({ selector: 'app-count-entry', imports: [RouterLink], templateUrl: './count-entry.html' })
export class StockCountEntryComponent {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly session = inject(SessionService);

  protected readonly locationLabel = COUNT_LOCATION_LABEL;
  protected readonly reasonLabel = COUNT_REASON_LABEL;
  protected readonly reasons = REASONS;
  protected readonly maxLines = MAX_COUNT_LINES;
  protected readonly maxNote = MAX_NOTE;
  protected readonly lines = signal<CountEntryLine[]>([]);
  protected readonly variantText = signal('');
  protected readonly lookupError = signal<string | null>(null);
  protected readonly lookupBusy = signal(false);
  protected readonly submitBusy = signal(false);
  protected readonly submitError = signal<string | null>(null);
  protected readonly pendingLink = signal(false);
  protected readonly announce = signal('');
  protected readonly showInvalid = signal(false);
  private key: string | null = null;
  private done = false;

  private readonly perms = computed(() => this.session.currentUser()?.permissions ?? []);
  protected readonly canShelf = computed(() => this.perms().includes('Stock.Count.Shelf'));
  protected readonly canWarehouse = computed(() => this.perms().includes('Stock.Count.Warehouse'));
  protected readonly canCount = computed(() => this.canShelf() || this.canWarehouse());
  private readonly chosen = signal<CountLocationCode | null>(null);
  protected readonly location = computed<CountLocationCode>(() => this.chosen() ?? (this.canShelf() ? 'SHELF_AREA' : 'WAREHOUSE'));
  protected readonly invalidCount = computed(() => this.lines().filter((l) => this.problem(l) !== null).length);
  protected readonly shelfCount = computed(() => this.lines().filter((l) => l.location === 'SHELF_AREA').length);
  protected readonly warehouseCount = computed(() => this.lines().filter((l) => l.location === 'WAREHOUSE').length);

  hasUnsaved(): boolean {
    return this.lines().length > 0 && !this.done;
  }

  protected setLocation(l: CountLocationCode): void {
    this.chosen.set(l);
  }

  /** Local precheck only (UX); the server is authoritative. */
  protected problem(l: CountEntryLine): string | null {
    return l.error ?? parseCountQuantity(l.qtyText, l.unit.allowsFractionalQuantity).error ?? this.noteProblem(l);
  }

  private noteProblem(l: CountEntryLine): string | null {
    return l.noteError ?? (l.reason === 'OTHER' && !l.note.trim() ? 'Diğer nedeni için not yazın.' : null);
  }

  /** Quantity error is only shown after the user typed something or tried to submit. */
  protected qtyError(l: CountEntryLine): string | null {
    if (l.error) return l.error;
    if (!l.qtyText.trim() && !this.showInvalid()) return null;
    return parseCountQuantity(l.qtyText, l.unit.allowsFractionalQuantity).error;
  }

  protected noteErr(l: CountEntryLine): string | null {
    if (l.noteError) return l.noteError;
    return this.showInvalid() ? this.noteProblem(l) : null;
  }

  protected async addVariant(): Promise<void> {
    if (this.lookupBusy() || !this.canCount()) return;
    const id = parseVariantId(this.variantText().trim());
    if (id === null) {
      this.lookupError.set('Varyant No yalnızca rakamlardan oluşmalı (1 ile 2147483647 arası).');
      return;
    }
    const loc = this.location();
    const rowId = `${id}-${loc}`;
    if (this.lines().some((l) => l.id === rowId)) {
      this.lookupError.set(`Varyant ${id} ${COUNT_LOCATION_LABEL[loc]} için zaten listede.`);
      this.focusQty(rowId);
      return;
    }
    if (this.lines().length >= MAX_COUNT_LINES) {
      this.lookupError.set('Bir sayımda en çok 100 satır olabilir.');
      return;
    }
    this.lookupBusy.set(true);
    this.lookupError.set(null);
    try {
      const v = await this.api.getVariant(id);
      const line: CountEntryLine = {
        id: rowId, variantId: v.variantId, sku: v.sku, name: v.productFamily.name, unit: v.unit, isActive: v.isActive,
        location: loc, qtyText: '', reason: 'COUNT', note: '', noteOpen: false, error: null, noteError: null,
      };
      this.lines.update((ls) => [line, ...ls]); // newest first: the new row sits next to the add bar
      this.announce.set(`${line.name} eklendi, ${this.lines().length} satır`);
      this.touched();
      this.variantText.set('');
      this.focusQty(rowId);
    } catch (e) {
      this.lookupError.set(e instanceof ApiError && e.status === 404 ? `Varyant ${id} bulunamadı.` : describeFailure(e).message);
    } finally {
      this.lookupBusy.set(false);
    }
  }

  protected onQty(id: string, text: string): void {
    this.patch(id, { qtyText: text, error: null });
    this.touched();
  }

  protected onQtyEnter(event: Event): void {
    event.preventDefault();
    document.getElementById('c-variant')?.focus();
  }

  protected onReason(id: string, reason: string): void {
    this.patch(id, { reason: reason as StockCountReason, noteOpen: reason === 'OTHER' || !!this.lines().find((l) => l.id === id)?.noteOpen, noteError: null });
    this.touched();
  }

  protected openNote(id: string): void {
    this.patch(id, { noteOpen: true });
  }

  protected onNote(id: string, note: string): void {
    this.patch(id, { note, noteError: null });
    this.touched();
  }

  protected remove(id: string): void {
    const list = this.lines();
    const i = list.findIndex((l) => l.id === id);
    this.lines.set(list.filter((l) => l.id !== id));
    this.touched();
    const next = list[i + 1] ?? list[i - 1];
    if (next) this.focusQty(next.id);
    else document.getElementById('c-variant')?.focus();
  }

  protected clear(): void {
    this.lines.set([]);
    this.showInvalid.set(false);
    this.touched();
  }

  protected firstInvalid(): void {
    const bad = this.lines().find((l) => this.problem(l));
    if (bad) this.focusQty(bad.id);
  }

  protected async submit(): Promise<void> {
    if (this.submitBusy()) return;
    if (this.lines().length === 0 || this.invalidCount() > 0) {
      this.showInvalid.set(true);
      return;
    }
    this.submitBusy.set(true);
    this.submitError.set(null);
    this.pendingLink.set(false);
    this.key ??= newIdempotencyKey(); // same key when retrying the same attempt
    try {
      const payload: StockCountLineInput[] = this.lines().map((l) => {
        const line: StockCountLineInput = { variantId: l.variantId, location: l.location, countedQuantity: parseCountQuantity(l.qtyText, l.unit.allowsFractionalQuantity).value!, reason: l.reason };
        if (l.note.trim()) line.note = l.note.trim();
        return line;
      });
      const created = await this.api.createStockCount(payload, this.key);
      this.done = true;
      await this.router.navigate(['/stok/sayim', created.value.stockCountId], { queryParams: { yeni: 1 } });
    } catch (e) {
      this.submitError.set(this.explain(e));
    } finally {
      this.submitBusy.set(false);
    }
  }

  private explain(e: unknown): string {
    if (!(e instanceof ApiError)) return describeFailure(e).message;
    const row = variantIdFromDetail(e.problem?.detail);
    const mark = (msg: string) => {
      if (row !== null) this.lines.update((ls) => ls.map((l) => (l.variantId === row ? { ...l, error: msg } : l)));
    };
    switch (e.code) {
      case 'VALIDATION_FAILED': {
        const errors = e.fieldErrors;
        let any = false;
        for (const [k, v] of Object.entries(errors)) {
          const m = /lines\[(\d+)\]\.(\w+)/i.exec(k);
          if (!m) continue;
          const id = this.lines()[Number(m[1])]?.id;
          if (!id) continue;
          any = true;
          const msg = v[0] ?? 'Geçersiz değer.';
          this.patch(id, /note/i.test(m[2]) ? { noteError: msg, noteOpen: true } : { error: msg });
        }
        return errors['lines']?.length ? 'Sayımda 1 ile 100 arası satır olmalı.' : any ? 'Girilen bilgiler geçersiz. İşaretli satırları düzeltin.' : describeFailure(e).message;
      }
      case 'FORBIDDEN':
        return 'Bu konumu sayma yetkiniz yok. İlgili satırları kaldırın.';
      case 'FRACTION_NOT_ALLOWED':
        mark('Bu birimde ondalık miktar girilemez.');
        return row !== null ? `${this.lines().find((l) => l.variantId === row)?.name ?? 'Varyant ' + row} için ondalık miktar girilemez.` : 'Bir satırda ondalık miktar girilemez.';
      case 'COUNT_PENDING':
        mark('Bu konumda onay bekleyen bir sayım var.');
        this.pendingLink.set(true);
        return 'Bu varyantın bu konumda onay bekleyen bir sayımı var. Önce o sayım sonuçlanmalı.';
      case 'IDEMPOTENCY_KEY_REUSED':
        this.key = null;
        return 'Bu istek farklı içerikle daha önce gönderilmiş. Sayfayı yenileyip tekrar deneyin.';
      case 'SERVICE_BUSY':
        return 'Sistem meşgul. Satırlarınız korundu; tekrar deneyin.';
      default:
        return describeFailure(e).message;
    }
  }

  private patch(id: string, p: Partial<CountEntryLine>): void {
    this.lines.update((ls) => ls.map((l) => (l.id === id ? { ...l, ...p } : l)));
  }

  private focusQty(id: string): void {
    setTimeout(() => document.getElementById('q-' + id)?.focus());
  }

  /** Any edit starts a new attempt: new key, stale error gone. */
  private touched(): void {
    this.key = null;
    this.submitError.set(null);
    this.pendingLink.set(false);
  }
}
