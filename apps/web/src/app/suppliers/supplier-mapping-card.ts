import { Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiClient, SupplierSummary } from '@yapi/shared-client';
import { CatalogFailure, describeCatalogFailure } from '../catalog/catalog-common';
import { SessionService } from '../core/session.service';
import {
  DraftIntent, MAX_MAPPED, MapRow, describeIntent, describeSupplierFailure, initials, intentOf, loadAllSuppliers, payloadKey, payloadOf, reapply, searchKey, tint,
} from './supplier-common';

/** Variant supplier mapping draft with ONE save (the contract replaces the whole list under the variant-wide ETag). Used on the product detail and edit pages. */
@Component({ selector: 'app-supplier-mapping-card', imports: [RouterLink], templateUrl: './supplier-mapping-card.html' })
export class SupplierMappingCardComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  readonly variantId = input.required<number>();

  protected readonly initials = initials;
  protected readonly tint = tint;
  protected readonly maxMapped = MAX_MAPPED;

  private readonly forbidden = signal(false);
  protected readonly hasManage = computed(() => !!this.session.currentUser()?.permissions.includes('Supplier.Manage'));
  protected readonly canEdit = computed(() => this.hasManage() && !this.forbidden());

  protected readonly state = signal<'loading' | 'ready' | 'error' | 'missing'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly rows = signal<MapRow[]>([]);
  protected readonly defaultId = signal<number | null>(null);
  private baseRows: MapRow[] = [];
  private baseDefault: number | null = null;
  private etag = '';
  protected readonly saving = signal(false);
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly saved = signal<string | null>(null);
  protected readonly badRowIds = signal<number[]>([]);
  protected readonly stale = signal<{ intent: DraftIntent; summary: string } | null>(null);
  protected readonly skipped = signal<string[]>([]);

  protected readonly options = signal<SupplierSummary[] | null>(null);
  protected readonly optionsFailed = signal(false);
  protected readonly search = signal('');
  protected readonly open = signal(false);
  protected readonly active = signal(0);

  protected readonly visible = computed(() => this.rows().filter((r) => !r.removed));
  protected readonly dirty = computed(() => this.state() === 'ready' && payloadKey(payloadOf(this.rows(), this.defaultId())) !== payloadKey(payloadOf(this.baseRows, this.baseDefault)));
  protected readonly candidates = computed(() => {
    const mapped = new Set(this.rows().map((r) => r.supplier.supplierId));
    const q = searchKey(this.search().trim());
    return (this.options() ?? []).filter((s) => !mapped.has(s.supplierId) && (!q || searchKey(s.name).includes(q) || searchKey(s.code).includes(q))).slice(0, 8);
  });
  protected readonly atCap = computed(() => this.visible().length >= MAX_MAPPED);

  hasUnsaved(): boolean {
    return this.dirty() && !this.saving();
  }

  ngOnInit(): void {
    void this.load();
  }

  protected async load(silent = false): Promise<void> {
    if (!silent) this.state.set('loading');
    this.loadFailure.set(null);
    try {
      const r = await this.api.getVariantSuppliers(this.variantId());
      this.setBase(r.value.items.map((i) => ({ supplier: i.supplier, isNew: false, removed: false })), r.value.items.find((i) => i.isDefault)?.supplier.supplierId ?? null, r.etag);
      this.state.set('ready');
    } catch (error) {
      if (silent) return; // keep the draft and the old ETag; Kaydet will report a stale list
      const f = describeCatalogFailure(error);
      this.state.set(f.kind === 'notFound' ? 'missing' : 'error');
      this.loadFailure.set({ ...f, message: 'Tedarikçiler yüklenemedi.' });
    }
  }

  private setBase(rows: MapRow[], defaultId: number | null, etag: string): void {
    this.etag = etag;
    this.baseRows = rows.map((r) => ({ ...r }));
    this.baseDefault = defaultId;
    this.rows.set(rows.map((r) => ({ ...r })));
    this.defaultId.set(defaultId);
  }

  /** Called by the page after another card saved (the ETag is variant-wide): refresh silently unless a draft would be lost. */
  async afterOtherSave(): Promise<void> {
    if (this.state() === 'ready' && !this.dirty() && !this.saving()) await this.load(true);
  }

  protected setDefault(id: number | null): void {
    this.defaultId.set(id);
  }

  protected remove(row: MapRow): void {
    this.rows.update((l) => (row.isNew ? l.filter((r) => r !== row) : l.map((r) => (r === row ? { ...r, removed: true } : r))));
    if (this.defaultId() === row.supplier.supplierId) this.defaultId.set(null);
    this.saved.set(null);
  }

  protected undo(row: MapRow): void {
    this.rows.update((l) => l.map((r) => (r === row ? { ...r, removed: false } : r)));
    if (this.baseDefault === row.supplier.supplierId) this.defaultId.set(row.supplier.supplierId);
  }

  protected discard(): void {
    this.rows.set(this.baseRows.map((r) => ({ ...r })));
    this.defaultId.set(this.baseDefault);
    this.badRowIds.set([]);
    this.failure.set(null);
  }

  // ---- picker ----
  protected async openPicker(): Promise<void> {
    this.open.set(true);
    if (this.options() !== null || !this.canEdit()) return;
    try {
      this.options.set((await loadAllSuppliers(this.api, true, 'name')).map(({ supplierId, code, name, isActive }) => ({ supplierId, code, name, isActive })));
    } catch {
      this.optionsFailed.set(true);
      this.options.set([]);
    }
  }

  protected onSearch(value: string): void {
    this.search.set(value);
    this.active.set(0);
    void this.openPicker();
  }

  protected onPickerKey(event: KeyboardEvent): void {
    const n = this.candidates().length;
    if (event.key === 'ArrowDown' && n) { event.preventDefault(); this.open.set(true); this.active.set((this.active() + 1) % n); }
    else if (event.key === 'ArrowUp' && n) { event.preventDefault(); this.active.set((this.active() - 1 + n) % n); }
    else if (event.key === 'Enter' && this.open() && n) { event.preventDefault(); this.add(this.candidates()[this.active()]); }
    else if (event.key === 'Escape' && this.open()) { event.preventDefault(); event.stopPropagation(); this.open.set(false); }
  }

  protected add(s: SupplierSummary): void {
    if (this.atCap() || this.rows().some((r) => r.supplier.supplierId === s.supplierId && !r.removed)) return;
    const existing = this.rows().find((r) => r.supplier.supplierId === s.supplierId);
    this.rows.update((l) => (existing ? l.map((r) => (r === existing ? { ...r, removed: false } : r)) : [...l, { supplier: s, isNew: true, removed: false }]));
    this.search.set('');
    this.open.set(false);
    this.saved.set(null);
    setTimeout(() => document.getElementById('map-radio-' + s.supplierId)?.focus());
  }

  // ---- save ----
  protected async save(): Promise<void> {
    if (this.saving() || !this.canEdit() || !this.dirty()) return;
    this.saving.set(true);
    this.failure.set(null);
    this.saved.set(null);
    this.badRowIds.set([]);
    this.stale.set(null);
    this.skipped.set([]);
    const sent = this.visible();
    try {
      const r = await this.api.replaceVariantSuppliers(this.variantId(), { suppliers: payloadOf(this.rows(), this.defaultId()) }, this.etag);
      this.setBase(r.value.items.map((i) => ({ supplier: i.supplier, isNew: false, removed: false })), r.value.items.find((i) => i.isDefault)?.supplier.supplierId ?? null, r.etag);
      this.saved.set('Tedarikçiler kaydedildi.');
      setTimeout(() => this.saved.set(null), 6000);
    } catch (error) {
      const f = describeSupplierFailure(error);
      if (f.conflict === 'stale') await this.onStale();
      else if (f.kind === 'validation') {
        const bad = Object.keys(f.fieldErrors).flatMap((k) => {
          const m = /suppliers\[(\d+)\]/i.exec(k);
          return m && sent[Number(m[1])] ? [sent[Number(m[1])].supplier.supplierId] : [];
        });
        this.badRowIds.set(bad);
        const names = sent.filter((r) => bad.includes(r.supplier.supplierId)).map((r) => r.supplier.name);
        this.failure.set({ ...f, message: names.length ? `${names.join(', ')} artık aktif olmadığı için eklenemez.` : 'Liste kaydedilemedi. Satırları kontrol edin.' });
      } else if (f.kind === 'network') {
        this.failure.set({ ...f, message: 'Bağlantı koptu. Kaydedilip kaydedilmediği belli değil; tekrar deneyin.' });
      } else {
        this.failure.set(f);
        if (f.kind === 'forbidden') this.forbidden.set(true);
        if (f.kind === 'notFound') this.state.set('missing');
      }
    } finally {
      this.saving.set(false);
    }
  }

  private async onStale(): Promise<void> {
    const intent = intentOf(this.baseRows, this.baseDefault, this.rows(), this.defaultId());
    const names = new Map<number, string>(this.rows().map((r) => [r.supplier.supplierId, r.supplier.name]));
    try {
      const r = await this.api.getVariantSuppliers(this.variantId());
      this.setBase(r.value.items.map((i) => ({ supplier: i.supplier, isNew: false, removed: false })), r.value.items.find((i) => i.isDefault)?.supplier.supplierId ?? null, r.etag);
      this.stale.set({ intent, summary: describeIntent(intent, (id) => names.get(id) ?? '#' + id) });
      this.failure.set({ kind: 'other', conflict: 'stale', fieldErrors: {}, message: 'Bu ürünün tedarikçi listesi siz düzenlerken değişti. Güncel liste yüklendi, değişiklikleriniz henüz kaydedilmedi.' });
    } catch (error) {
      this.failure.set(describeSupplierFailure(error));
    }
  }

  protected reapplyDraft(): void {
    const s = this.stale();
    if (!s) return;
    const result = reapply(this.baseRows, this.baseDefault, s.intent);
    this.rows.set(result.rows);
    this.defaultId.set(result.defaultId);
    this.skipped.set(result.skipped);
    this.stale.set(null);
    this.failure.set(null);
  }

  protected dismissStale(): void {
    this.stale.set(null);
    this.failure.set(null);
  }
}
