import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, ProcurementRequest, PurchaseOrder, VariantSupplier } from '@yapi/shared-client';
import { PoCreateDialogComponent } from './po-create-dialog';
import { fieldMessage } from '../catalog/catalog-common';
import { formatDateTime } from '../core/format';
import { formatQuantity, toMillis } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { NeedBridgeComponent } from './need-bridge';
import {
  ProcurementBus, ProcurementFailure, REJECT_PRESETS, describeProcurementFailure, eventText, formatSigned, parseOrderQuantity, quantityDelta, statusView, triggerLabel,
} from './procurement-common';

const REASON_MAX = 500;
const trimQty = (q: string): string => formatQuantity(q).replace(/\./g, '').replace(',', '.');

/** `/tedarik/talepler/:id`: request panel (W10 6). ETag comes from the detail GET and is chained through the writes. */
@Component({ selector: 'app-procurement-detail', imports: [RouterLink, ModalDirective, NeedBridgeComponent, PoCreateDialogComponent], templateUrl: './procurement-detail.html' })
export class ProcurementDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly bus = inject(ProcurementBus);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private etag = '';

  protected readonly presets = REJECT_PRESETS;
  protected readonly reasonMax = REASON_MAX;
  protected readonly fq = formatQuantity;
  protected readonly fs = formatSigned;
  protected readonly qd = quantityDelta;
  protected readonly statusView = statusView;
  protected readonly triggerLabel = triggerLabel;
  protected readonly eventText = eventText;
  protected readonly when = formatDateTime;

  protected readonly state = signal<'loading' | 'ready' | 'notFound' | 'error'>('loading');
  protected readonly loadMessage = signal('');
  protected readonly req = signal<ProcurementRequest | null>(null);
  protected readonly qtyText = signal('');
  protected readonly supplierSel = signal<number | null>(null);
  protected readonly options = signal<VariantSupplier[] | null>(null);
  protected readonly optionsFailed = signal(false);
  protected readonly saving = signal(false);
  protected readonly failure = signal<ProcurementFailure | null>(null);
  protected readonly qtyError = signal<string | null>(null);
  protected readonly supplierError = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly suggestionNote = signal<string | null>(null);
  protected readonly forbidden = signal(false);
  protected readonly showAllEvents = signal(false);

  // reject dialog
  protected readonly rejectOpen = signal(false);
  protected readonly reason = signal('');
  protected readonly reasonError = signal<string | null>(null);
  protected readonly rejecting = signal(false);
  protected readonly confirmReason = signal(false);
  protected readonly rejectFailure = signal<ProcurementFailure | null>(null);

  protected readonly canApprove = computed(() => !!this.session.currentUser()?.permissions.includes('Procurement.Approve') && !this.forbidden());
  protected readonly canCatalog = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Read'));
  protected readonly canManageCatalog = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly canSupplier = computed(() => !!this.session.currentUser()?.permissions.includes('Supplier.Manage'));
  protected readonly pending = computed(() => this.req()?.status === 'PENDING_APPROVAL');
  protected readonly editable = computed(() => this.canApprove() && this.pending());
  protected readonly parsedQty = computed(() => parseOrderQuantity(this.qtyText(), this.req()?.unit.allowsFractionalQuantity ?? false));
  protected readonly liveQuantity = computed(() => this.parsedQty().value ?? this.req()?.quantity ?? null);
  protected readonly qtyDirty = computed(() => {
    const r = this.req();
    if (!r) return false;
    const p = this.parsedQty().value;
    return p === null ? this.qtyText().trim() !== trimQty(r.quantity) : toMillis(p) !== toMillis(r.quantity);
  });
  protected readonly supplierDirty = computed(() => this.supplierSel() !== (this.req()?.supplier?.supplierId ?? null));
  protected readonly dirty = computed(() => this.editable() && (this.qtyDirty() || this.supplierDirty()));
  protected readonly delta = computed(() => quantityDelta(this.liveQuantity() ?? '0.000', this.req()?.suggestedQuantity ?? '0.000'));
  protected readonly showUseSuggestion = computed(() => {
    const r = this.req();
    const s = r ? toMillis(r.suggestedQuantity) : null;
    return !!r && s !== null && s > 0n && toMillis(this.parsedQty().value ?? '') !== s;
  });
  /** The saved supplier is not selectable any more (inactive or mapping removed). */
  protected readonly savedSupplierGone = computed(() => {
    const s = this.req()?.supplier;
    const list = this.options();
    if (!s || !list) return false;
    const m = list.find((o) => o.supplier.supplierId === s.supplierId);
    return !m || !m.supplier.isActive || !s.isActive;
  });
  protected readonly events = computed(() => {
    const e = [...(this.req()?.events ?? [])].reverse();
    return this.showAllEvents() ? e : e.slice(0, 5);
  });

  protected readonly convertOpen = signal(false);
  protected readonly canConvert = computed(() => { const r = this.req(); return this.editable() && !this.dirty() && !!r?.supplier?.isActive && !!r.isActive; });
  /** One-line order built from the saved request; its etag is the version loaded/chained here. */
  protected readonly convertRows = computed(() => { const r = this.req(); return r ? [{ ...r, etag: this.etag }] : []; });

  protected openConvert(): void {
    if (this.canConvert() && !this.saving()) this.convertOpen.set(true);
  }
  protected onCreated(po: PurchaseOrder): void {
    this.convertOpen.set(false);
    this.bus.bump();
    void this.router.navigate(['/tedarik/siparisler', po.purchaseOrderId], { state: { created: po.lines.length } });
  }
  protected onStale(): void {
    this.convertOpen.set(false);
    void this.refreshStale(false);
  }

  hasUnsaved(): boolean {
    return this.dirty() && !this.saving();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((p) => {
      const id = p.get('id') ?? '';
      if (!/^[1-9]\d{0,15}$/.test(id) || !Number.isSafeInteger(Number(id))) {
        this.state.set('notFound');
        return;
      }
      void this.load(Number(id));
    });
  }

  protected get id(): number {
    return Number(this.route.snapshot.paramMap.get('id'));
  }

  protected async load(id = this.id, keepTyped = false): Promise<void> {
    const seq = ++this.seq;
    const previous = this.req();
    if (!keepTyped) this.state.set('loading');
    this.notice.set(null);
    try {
      const r = await this.api.getProcurementRequest(id);
      if (seq !== this.seq) return;
      const keep = keepTyped && r.value.status === 'PENDING_APPROVAL';
      if (previous && previous.procurementRequestId === id && previous.suggestedQuantity !== r.value.suggestedQuantity) {
        this.suggestionNote.set(`Öneri güncellendi: ${formatQuantity(previous.suggestedQuantity)} → ${formatQuantity(r.value.suggestedQuantity)}.`);
      } else if (!keepTyped) this.suggestionNote.set(null);
      this.etag = r.etag;
      this.req.set(r.value);
      if (!keep) {
        this.qtyText.set(trimQty(r.value.quantity));
        this.supplierSel.set(r.value.supplier?.supplierId ?? null);
      }
      this.failure.set(null);
      this.qtyError.set(null);
      this.supplierError.set(null);
      this.state.set('ready');
      if (!previous || previous.variantId !== r.value.variantId) void this.loadOptions(r.value.variantId);
    } catch (error) {
      if (seq !== this.seq) return;
      const f = describeProcurementFailure(error);
      if (f.kind === 'notFound') this.state.set('notFound');
      else {
        this.loadMessage.set(f.kind === 'forbidden' ? 'Bu talebi görüntüleme yetkiniz yok.' : 'Talep yüklenemedi.');
        this.state.set('error');
      }
    }
  }

  protected async loadOptions(variantId = this.req()?.variantId): Promise<void> {
    if (variantId === undefined) return;
    this.optionsFailed.set(false);
    try {
      this.options.set((await this.api.getVariantSuppliers(variantId)).value.items);
    } catch {
      this.options.set(null);
      this.optionsFailed.set(true);
    }
  }

  protected useSuggestion(): void {
    const r = this.req();
    if (r) this.qtyText.set(trimQty(r.suggestedQuantity));
  }

  protected setSupplier(value: string): void {
    this.supplierSel.set(value === '' ? null : Number(value));
    this.supplierError.set(null);
  }

  // ---- save: quantity first, then supplier, ETag chained, never in parallel (spec 7) ----
  protected async save(event?: Event): Promise<void> {
    event?.preventDefault();
    const r = this.req();
    if (!r || this.saving() || !this.editable() || !this.dirty()) return;
    this.failure.set(null);
    this.qtyError.set(null);
    this.supplierError.set(null);
    this.notice.set(null);
    if (this.qtyDirty()) {
      const p = this.parsedQty();
      if (p.error) {
        this.qtyError.set(p.error);
        document.getElementById('proc-qty')?.focus();
        return;
      }
    }
    this.saving.set(true);
    let step: 'quantity' | 'supplier' = 'quantity';
    try {
      let saved = false;
      if (this.qtyDirty()) {
        const res = await this.api.changeProcurementQuantity(r.procurementRequestId, this.parsedQty().value!, this.etag);
        this.etag = res.etag;
        this.req.set(res.value);
        saved = true;
        if (this.supplierDirty()) this.notice.set('Miktar kaydedildi.');
      }
      if (this.supplierDirty()) {
        step = 'supplier';
        const res = await this.api.changeProcurementSupplier(r.procurementRequestId, this.supplierSel(), this.etag);
        this.etag = res.etag;
        this.req.set(res.value);
        saved = true;
      }
      if (saved) {
        this.notice.set('Talep güncellendi.');
        this.bus.bump();
      }
    } catch (error) {
      await this.onWriteError(error, step);
    } finally {
      this.saving.set(false);
    }
  }

  private async onWriteError(error: unknown, step: 'quantity' | 'supplier'): Promise<void> {
    const f = describeProcurementFailure(error);
    if (f.pconflict === 'invalidState') {
      await this.load(this.id);
      this.failure.set(f);
      this.bus.bump();
      return;
    }
    if (f.kind === 'forbidden') this.forbidden.set(true);
    if (f.kind === 'notFound') {
      this.state.set('notFound');
      this.bus.bump();
      return;
    }
    if (f.pconflict === 'fraction') this.qtyError.set(f.message);
    else if (f.pconflict === 'notMapped' || f.pconflict === 'inactive') {
      this.supplierError.set(f.message);
      this.supplierSel.set(this.req()?.supplier?.supplierId ?? null);
      void this.loadOptions();
    } else if (f.kind === 'validation' && Object.keys(f.fieldErrors).length > 0) {
      const own = step === 'quantity' ? 'quantity' : 'supplierId';
      const text = fieldMessage(f.fieldErrors, own) !== null ? 'Geçerli bir değer girin.' : null;
      if (text && step === 'quantity') this.qtyError.set(text);
      else if (text) this.supplierError.set(text);
      else this.failure.set(f);
    } else this.failure.set(f);
    if (f.pconflict === 'fraction') document.getElementById('proc-qty')?.focus();
  }

  protected async refreshStale(keepTyped: boolean): Promise<void> {
    this.failure.set(null);
    await this.load(this.id, keepTyped);
    this.bus.bump();
  }

  // ---- reject ----
  protected openReject(): void {
    if (!this.editable() || this.saving()) return;
    this.reason.set('');
    this.reasonError.set(null);
    this.rejectFailure.set(null);
    this.confirmReason.set(false);
    this.rejectOpen.set(true);
  }
  protected requestCloseReject(): void {
    if (this.rejecting()) return;
    if (this.reason().trim() !== '') this.confirmReason.set(true);
    else this.rejectOpen.set(false);
  }
  protected discardReason(): void {
    this.confirmReason.set(false);
    this.rejectOpen.set(false);
  }

  protected async reject(event?: Event): Promise<void> {
    event?.preventDefault();
    const r = this.req();
    const text = this.reason().trim();
    if (!r || this.rejecting()) return;
    if (!text) { this.reasonError.set('Gerekçe yazın.'); return; }
    if (text.length > REASON_MAX) { this.reasonError.set('En fazla 500 karakter.'); return; }
    this.rejecting.set(true);
    this.reasonError.set(null);
    this.rejectFailure.set(null);
    try {
      const res = await this.api.rejectProcurementRequest(r.procurementRequestId, text, this.etag);
      this.etag = res.etag;
      this.req.set(res.value);
      this.qtyText.set(trimQty(res.value.quantity));
      this.supplierSel.set(res.value.supplier?.supplierId ?? null);
      this.rejectOpen.set(false);
      this.notice.set('Talep reddedildi.');
      this.bus.bump();
      setTimeout(() => document.getElementById('proc-title')?.focus());
    } catch (error) {
      const f = describeProcurementFailure(error);
      if (f.kind === 'validation' && fieldMessage(f.fieldErrors, 'reason') !== null) this.reasonError.set('Geçerli bir gerekçe yazın.');
      else if (f.pconflict === 'stale' || f.pconflict === 'invalidState') {
        this.rejectOpen.set(false);
        if (f.pconflict === 'invalidState') { await this.load(this.id); this.bus.bump(); }
        this.failure.set(f);
      } else {
        if (f.kind === 'forbidden') this.forbidden.set(true);
        this.rejectFailure.set(f);
      }
    } finally {
      this.rejecting.set(false);
    }
  }

  protected close(): void {
    void this.router.navigate(['/tedarik/talepler'], { queryParamsHandling: 'preserve' });
  }
}
