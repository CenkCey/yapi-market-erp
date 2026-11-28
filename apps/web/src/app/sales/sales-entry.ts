import { Component, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ApiClient, ApiError, ProductVariantDetail, UnitSummary, newIdempotencyKey, parseVariantId } from '@yapi/shared-client';
import { describeFailure } from '../core/error-messages';
import { formatTry } from '../core/format';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';
import { centsToMoney, estimatedTotal, lineCents, parseQuantity, variantIdFromDetail } from './sales-basket';

export interface BasketLine {
  variantId: number;
  sku: string;
  name: string;
  unit: UnitSummary;
  unitPrice: string;
  shelfAvailable: string;
  qtyText: string;
  error: string | null;
}

export const MAX_LINES = 100;

@Component({
  selector: 'app-sales-entry',
  templateUrl: './sales-entry.html',
})
export class SalesEntryComponent {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);

  protected readonly formatTry = formatTry;
  protected readonly formatQuantity = formatQuantity;
  protected readonly maxLines = MAX_LINES;
  protected readonly lines = signal<BasketLine[]>([]);
  protected readonly variantText = signal('');
  protected readonly lookupError = signal<string | null>(null);
  protected readonly lookupBusy = signal(false);
  protected readonly submitBusy = signal(false);
  protected readonly submitError = signal<string | null>(null);
  protected readonly announce = signal('');
  private key: string | null = null;
  private done = false;

  /** Display only: sum of quantity x unit price; the server keeps the price at the moment of the sale. */
  protected readonly total = computed(() =>
    formatTry(estimatedTotal(this.lines().map((l) => ({ unitPrice: l.unitPrice, quantity: parseQuantity(l.qtyText, true) ?? '0' })))),
  );
  protected readonly totalQty = computed(() =>
    formatQuantity(millisToCanonical(this.lines().reduce((s, l) => s + (toMillis(parseQuantity(l.qtyText, true) ?? '0') ?? 0n), 0n))),
  );
  /** Local precheck only (UX); the server is authoritative. */
  protected readonly blocker = computed<string | null>(() => {
    const lines = this.lines();
    if (lines.length === 0) return 'Sepet boş.';
    const bad = lines.find((l) => this.lineProblem(l));
    return bad ? `Düzeltilmesi gereken satır var (${bad.sku}).` : null;
  });

  hasUnsaved(): boolean {
    return this.lines().length > 0 && !this.done;
  }

  protected lineProblem(l: BasketLine): string | null {
    if (l.error) return l.error;
    const q = parseQuantity(l.qtyText, l.unit.allowsFractionalQuantity);
    if (q === null) return l.unit.allowsFractionalQuantity ? 'Miktar sıfırdan büyük olmalı (en çok 3 ondalık).' : 'Miktar sıfırdan büyük tam sayı olmalı.';
    if ((toMillis(q) ?? 0n) > (toMillis(l.shelfAvailable) ?? 0n)) return `Raf stoğu ${formatQuantity(l.shelfAvailable)} ${l.unit.code}; miktar aşıyor.`;
    return null;
  }

  protected lineTotal(l: BasketLine): string {
    return formatTry(centsToMoney(lineCents(l.unitPrice, parseQuantity(l.qtyText, true) ?? '0') ?? 0n));
  }

  protected async addVariant(): Promise<void> {
    const id = parseVariantId(this.variantText());
    if (id === null) {
      this.lookupError.set('Varyant No yalnızca rakamlardan oluşmalı (1 ile 2147483647 arası).');
      return;
    }
    const existing = this.lines().find((l) => l.variantId === id);
    if (!existing && this.lines().length >= MAX_LINES) {
      this.lookupError.set(`Bir satışta en çok ${MAX_LINES} satır olabilir.`);
      return;
    }
    this.lookupBusy.set(true);
    this.lookupError.set(null);
    try {
      if (existing) {
        const next = (toMillis(parseQuantity(existing.qtyText, true) ?? '0') ?? 0n) + 1000n;
        this.patch(id, { qtyText: formatQuantity(millisToCanonical(next)), error: null });
        this.announce.set(`${existing.name} miktarı artırıldı`);
      } else {
        const v = await this.api.getVariant(id);
        if (!v.isActive) {
          this.lookupError.set(`Varyant ${id} pasif, satışa eklenemez.`);
          return;
        }
        this.lines.update((ls) => [...ls, toLine(v)]);
        this.announce.set(`${v.productFamily.name} eklendi, ${this.lines().length} satır`);
      }
      this.touched();
      this.variantText.set('');
    } catch (e) {
      this.lookupError.set(describeFailure(e).message);
    } finally {
      this.lookupBusy.set(false);
    }
  }

  protected onQty(id: number, text: string): void {
    this.patch(id, { qtyText: text, error: null });
    this.touched();
  }

  protected step(id: number, dir: 1 | -1): void {
    const l = this.lines().find((x) => x.variantId === id);
    if (!l) return;
    const cur = toMillis(parseQuantity(l.qtyText, true) ?? '1.000') ?? 1000n;
    const next = cur + BigInt(dir) * 1000n;
    this.onQty(id, millisToCanonical(next < 1000n ? 1000n : next).replace(/\.0+$|(\.\d*[1-9])0+$/, '$1'));
  }

  protected remove(id: number): void {
    this.lines.update((ls) => ls.filter((l) => l.variantId !== id));
    this.touched();
  }

  protected clear(): void {
    if (this.lines().length > 3 && !window.confirm('Sepetteki tüm satırlar silinsin mi?')) return;
    this.lines.set([]);
    this.touched();
  }

  protected async submit(): Promise<void> {
    if (this.submitBusy() || this.blocker()) return;
    this.submitBusy.set(true);
    this.submitError.set(null);
    this.key ??= newIdempotencyKey(); // same key when retrying the same attempt
    try {
      const payload = this.lines().map((l) => ({ variantId: l.variantId, quantity: parseQuantity(l.qtyText, l.unit.allowsFractionalQuantity)! }));
      const sale = await this.api.createSale(payload, this.key);
      this.done = true;
      await this.router.navigate(['/satis', sale.value.saleId], { queryParams: { yeni: 1 } });
    } catch (e) {
      let message = describeFailure(e).message;
      if (e instanceof ApiError) {
        const row = variantIdFromDetail(e.problem?.detail);
        if (e.code === 'INSUFFICIENT_STOCK') {
          message = 'Raf stoğu yetersiz. Hiçbir satış kaydedilmedi.';
          if (row !== null) this.patch(row, { error: 'Raf stoğu bu miktar için yetersiz.' });
        } else if (e.code === 'FRACTION_NOT_ALLOWED') {
          message = 'Bu birim ondalık miktar kabul etmiyor.';
        } else if (e.code === 'VARIANT_INACTIVE') {
          message = 'Sepette pasif bir varyant var.';
          if (row !== null) this.patch(row, { error: 'Varyant pasif.' });
        } else if (e.code === 'IDEMPOTENCY_KEY_REUSED') {
          this.key = null;
          message = 'İstek anahtarı çakıştı. Sepeti kontrol edip tekrar deneyin.';
        }
      }
      this.submitError.set(message);
    } finally {
      this.submitBusy.set(false);
    }
  }

  private patch(id: number, p: Partial<BasketLine>): void {
    this.lines.update((ls) => ls.map((l) => (l.variantId === id ? { ...l, ...p } : l)));
  }

  /** Any basket edit starts a new attempt: new key, stale error gone. */
  private touched(): void {
    this.key = null;
    this.submitError.set(null);
  }
}

function toLine(v: ProductVariantDetail): BasketLine {
  return {
    variantId: v.variantId,
    sku: v.sku,
    name: v.productFamily.name,
    unit: v.unit,
    unitPrice: v.salesPrice,
    shelfAvailable: v.stock.shelf.available,
    qtyText: '1',
    error: null,
  };
}
