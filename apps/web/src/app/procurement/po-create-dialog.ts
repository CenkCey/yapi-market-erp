import { Component, computed, inject, input, output, signal } from '@angular/core';
import { ApiClient, ProcurementRequestListItem, PurchaseOrder, newIdempotencyKey } from '@yapi/shared-client';
import { fieldMessage } from '../catalog/catalog-common';
import { formatQuantity, toMillis } from '../core/quantity';
import { ModalDirective } from '../stock/modal.directive';
import { PoFailure, describePoFailure } from './po-common';
import { parseOrderQuantity, quantityDelta } from './procurement-common';

const trimQty = (q: string): string => formatQuantity(q).replace(/\./g, '').replace(',', '.');

/** W12 4.2: approve selected requests of ONE supplier into one order. Versions are the list etags captured at selection time. */
@Component({ selector: 'app-po-create-dialog', imports: [ModalDirective], templateUrl: './po-create-dialog.html' })
export class PoCreateDialogComponent {
  private readonly api = inject(ApiClient);
  private key = newIdempotencyKey();
  private keySig = '';

  readonly rows = input.required<ProcurementRequestListItem[]>();
  readonly created = output<PurchaseOrder>();
  readonly dismissed = output<void>();
  /** Stale selection: the host reloads the list and clears the selection. */
  readonly reload = output<void>();

  protected readonly fq = formatQuantity;
  protected readonly delta = quantityDelta;
  protected readonly texts = signal<Record<number, string> | null>(null);
  protected readonly removed = signal<ReadonlySet<number>>(new Set());
  protected readonly rowErrors = signal<Record<number, string>>({});
  protected readonly failure = signal<PoFailure | null>(null);
  protected readonly busy = signal(false);
  protected readonly confirmDiscard = signal(false);

  protected readonly lines = computed(() => this.rows().filter((r) => !this.removed().has(r.procurementRequestId)));
  protected readonly supplier = computed(() => this.rows()[0]?.supplier ?? null);
  protected readonly units = computed(() => new Set(this.lines().map((l) => l.unit.unitId)));
  protected readonly dirty = computed(() => this.removed().size > 0 || this.rows().some((r) => this.text(r) !== trimQty(r.quantity)));
  protected readonly canSubmit = computed(() => !this.busy() && this.lines().length > 0 && this.failure()?.tag !== 'keyReused');
  protected readonly totalUnits = computed(() => {
    if (this.units().size !== 1) return null;
    return this.lines().reduce((a, l) => a + (toMillis(parseOrderQuantity(this.text(l), true).value ?? '') ?? 0n), 0n);
  });

  protected text(r: ProcurementRequestListItem): string {
    return this.texts()?.[r.procurementRequestId] ?? trimQty(r.quantity);
  }
  protected parsed(r: ProcurementRequestListItem): { value: string | null; error: string | null } {
    return parseOrderQuantity(this.text(r), r.unit.allowsFractionalQuantity);
  }
  protected setText(r: ProcurementRequestListItem, v: string): void {
    this.texts.update((t) => ({ ...(t ?? {}), [r.procurementRequestId]: v }));
    this.rowErrors.update((e) => { const n = { ...e }; delete n[r.procurementRequestId]; return n; });
  }
  protected remove(id: number): void {
    this.removed.update((s) => new Set(s).add(id));
  }
  protected total(): string {
    const v = this.totalUnits();
    if (v === null) return '';
    const d = v.toString().padStart(4, '0');
    return formatQuantity(`${d.slice(0, -3)}.${d.slice(-3)}`);
  }

  /** Enter moves to the next quantity field; approval is irreversible so it never submits (D2). */
  protected onEnter(event: Event): void {
    event.preventDefault();
    const inputs = Array.from((event.target as HTMLElement).closest('form')!.querySelectorAll<HTMLInputElement>('input.po-qty'));
    inputs[inputs.indexOf(event.target as HTMLInputElement) + 1]?.focus();
  }

  protected requestDismiss(): void {
    if (this.busy()) return;
    if (this.dirty()) this.confirmDiscard.set(true);
    else this.dismissed.emit();
  }

  protected async submit(event?: Event): Promise<void> {
    event?.preventDefault();
    if (!this.canSubmit()) return;
    const errors: Record<number, string> = {};
    for (const r of this.lines()) { const e = this.parsed(r).error; if (e) errors[r.procurementRequestId] = e; }
    this.rowErrors.set(errors);
    const firstBad = this.lines().find((r) => errors[r.procurementRequestId]);
    if (firstBad) { document.getElementById('po-qty-' + firstBad.procurementRequestId)?.focus(); return; }
    const supplier = this.supplier()!;
    const lines = this.lines().map((r) => ({ procurementRequestId: r.procurementRequestId, quantity: this.parsed(r).value!, version: r.etag }));
    // Same body = same key (safe retry); any change of lines/quantities = new key.
    const sig = JSON.stringify([supplier.supplierId, [...lines].sort((a, b) => a.procurementRequestId - b.procurementRequestId)]);
    if (sig !== this.keySig) { this.keySig = sig; this.key = newIdempotencyKey(); }
    this.busy.set(true);
    this.failure.set(null);
    try {
      this.created.emit((await this.api.createPurchaseOrder(supplier.supplierId, lines, this.key)).value);
    } catch (error) {
      const f = describePoFailure(error, 'create');
      if (f.tag === 'validation') {
        const next: Record<number, string> = {};
        lines.forEach((l, i) => { const m = fieldMessage(f.fieldErrors, `lines[${i}].quantity`); if (m) next[l.procurementRequestId] = m; });
        this.rowErrors.set(next);
        if (Object.keys(next).length === 0) this.failure.set(f);
      } else this.failure.set(f);
      if (f.tag === 'fraction') document.getElementById('po-qty-' + lines[0].procurementRequestId)?.focus();
    } finally {
      this.busy.set(false);
    }
  }
}
