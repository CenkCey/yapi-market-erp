import { Component, DestroyRef, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { ApiClient, ProcurementRequestListItem, PurchaseOrder } from '@yapi/shared-client';
import { CatalogFailure } from '../catalog/catalog-common';
import { formatQuantity } from '../core/quantity';
import { formatDateTime } from '../core/format';
import { SessionService } from '../core/session.service';
import { searchKey } from '../suppliers/supplier-common';
import { PoCreateDialogComponent } from './po-create-dialog';
import { MAX_ORDER_LINES } from './po-common';
import { LANES, LANE_STATUS, Lane, PROCUREMENT_PAGE_SIZE, ProcurementBus, SORT_LABELS, SORT_PARAMS, describeProcurementFailure, quantityDelta, relativeAge, statusView, triggerLabel } from './procurement-common';

/** `/tedarik/talepler`: approval inbox (W10). The detail panel is the child route `:id`. */
@Component({ selector: 'app-procurement-list', imports: [RouterLink, RouterLinkActive, RouterOutlet, PoCreateDialogComponent], templateUrl: './procurement-list.html' })
export class ProcurementListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly bus = inject(ProcurementBus);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;

  protected readonly lanes = LANES;
  protected readonly sortLabels = SORT_LABELS;
  protected readonly fq = formatQuantity;
  protected readonly statusView = statusView;
  protected readonly triggerLabel = triggerLabel;
  protected readonly delta = quantityDelta;
  protected readonly age = relativeAge;
  protected readonly when = formatDateTime;

  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly items = signal<ProcurementRequestListItem[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly lane = signal<Lane>('bekleyen');
  protected readonly sort = signal('yeni');
  protected readonly page = signal(1);
  protected readonly variantId = signal<number | null>(null);
  protected readonly query = signal('');
  protected readonly onlyNoSupplier = signal(false);
  protected readonly invalidParam = signal(false);
  protected readonly detailOpen = signal(false);
  /** Snapshot taken when the row is ticked: its `etag` is the version the approver saw (W12 4.1). */
  protected readonly selected = signal<ReadonlyMap<number, ProcurementRequestListItem>>(new Map());
  protected readonly dialogOpen = signal(false);
  protected readonly flash = signal<string | null>(null);
  protected readonly maxLines = MAX_ORDER_LINES;
  private readonly session = inject(SessionService);
  protected readonly canApprove = computed(() => !!this.session.currentUser()?.permissions.includes('Procurement.Approve'));
  protected readonly selectedRows = computed(() => [...this.selected().values()]);
  protected readonly supplierGroups = computed(() => {
    const g = new Map<number, { name: string; count: number }>();
    for (const r of this.selectedRows()) { const s = r.supplier!; g.set(s.supplierId, { name: s.name, count: (g.get(s.supplierId)?.count ?? 0) + 1 }); }
    return g;
  });
  protected readonly duplicateVariant = computed(() => {
    const seen = new Set<number>();
    return this.selectedRows().find((r) => seen.size === seen.add(r.variantId).size) ?? null;
  });
  protected readonly convertBlocked = computed(() => this.supplierGroups().size > 1 || this.duplicateVariant() !== null);
  protected readonly bestSupplier = computed(() => [...this.supplierGroups()].sort((a, b) => b[1].count - a[1].count)[0] ?? null);

  protected readonly filtering = computed(() => this.query().trim() !== '' || this.onlyNoSupplier());
  protected readonly rows = computed(() => {
    const q = searchKey(this.query().trim());
    return this.items().filter((i) => (!this.onlyNoSupplier() || i.supplier === null) && (!q || [i.productFamilyName, i.sku, i.supplier?.name, i.supplier?.code].some((v) => searchKey(v).includes(q))));
  });
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / PROCUREMENT_PAGE_SIZE)));
  protected readonly showSelect = computed(() => this.lane() === 'bekleyen' && this.canApprove());
  protected readonly mixed = computed(() => this.lane() === 'tumu');
  protected readonly selectable = computed(() => this.rows().filter((r) => this.isSelectable(r)));
  protected readonly allSelected = computed(() => this.selectable().length > 0 && this.selectable().every((r) => this.selected().has(r.procurementRequestId)));
  protected readonly someSelected = computed(() => this.selected().size > 0 && !this.allSelected());
  protected readonly supplierCount = computed(() => this.supplierGroups().size);

  constructor() {
    // A write in the detail panel bumps the bus: reload without the skeleton.
    effect(() => {
      if (this.bus.version() > 0) untracked(() => void this.load(false));
    });
  }

  ngOnInit(): void {
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((q) => {
      const durum = q.get('durum');
      const sirala = q.get('sirala');
      const sayfa = q.get('sayfa');
      const urun = q.get('urun');
      const validLane = durum === null || LANES.some((l) => l[0] === durum);
      const validSort = sirala === null || sirala in SORT_PARAMS;
      const validPage = sayfa === null || /^[1-9]\d{0,5}$/.test(sayfa);
      const validVariant = urun === null || /^[1-9]\d{0,15}$/.test(urun);
      this.invalidParam.set(!(validLane && validSort && validPage && validVariant));
      this.lane.set(validLane && durum !== null ? (durum as Lane) : 'bekleyen');
      this.sort.set(validSort && sirala !== null ? sirala : 'yeni');
      this.page.set(validPage && sayfa !== null ? Number(sayfa) : 1);
      this.variantId.set(validVariant && urun !== null ? Number(urun) : null);
      this.query.set(q.get('ara') ?? '');
      this.selected.set(new Map());
      void this.load(true);
    });
  }

  protected async load(showSkeleton = true): Promise<void> {
    const seq = ++this.seq;
    if (showSkeleton) this.state.set('loading');
    this.failure.set(null);
    try {
      const status = LANE_STATUS[this.lane()];
      const r = await this.api.listProcurementRequests({
        page: this.page(), pageSize: PROCUREMENT_PAGE_SIZE, sort: SORT_PARAMS[this.sort()],
        ...(status ? { status } : {}), ...(this.variantId() !== null ? { variantId: this.variantId()! } : {}),
      });
      if (seq !== this.seq) return;
      this.items.set(r.items);
      this.totalCount.set(r.totalCount);
      this.state.set('ready');
    } catch (error) {
      if (seq !== this.seq) return;
      const f = describeProcurementFailure(error);
      this.failure.set(f.kind === 'forbidden' ? { ...f, message: 'Bu sayfayı görüntüleme yetkiniz yok.' } : { ...f, message: 'Talepler yüklenemedi.' });
      this.state.set('error');
    }
  }

  protected nav(params: Record<string, string | null>): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: params, queryParamsHandling: 'merge', replaceUrl: true });
  }
  protected setLane(l: Lane): void { this.nav({ durum: l === 'bekleyen' ? null : l, sayfa: null }); }
  protected setSort(v: string): void { this.nav({ sirala: v === 'yeni' ? null : v, sayfa: null }); }
  protected goToPage(p: number): void { this.nav({ sayfa: p <= 1 ? null : String(Math.min(p, this.totalPages())) }); }
  protected clearFilters(): void { this.query.set(''); this.onlyNoSupplier.set(false); this.nav({ urun: null, sayfa: null }); }
  protected onLaneKey(event: KeyboardEvent): void {
    const d = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : event.key === 'ArrowLeft' || event.key === 'ArrowUp' ? -1 : 0;
    if (!d) return;
    event.preventDefault();
    this.setLane(LANES[(LANES.findIndex((l) => l[0] === this.lane()) + d + LANES.length) % LANES.length][0]);
  }

  /** UX hint only (D6): the 409 handling resolves stale flags. */
  protected isSelectable(r: ProcurementRequestListItem): boolean {
    return r.status === 'PENDING_APPROVAL' && r.supplier !== null && r.supplier.isActive && r.isActive;
  }
  protected atLimit(r: ProcurementRequestListItem): boolean {
    return this.selected().size >= MAX_ORDER_LINES && !this.selected().has(r.procurementRequestId);
  }
  protected toggle(r: ProcurementRequestListItem, on: boolean): void {
    this.selected.update((s) => { const n = new Map(s); if (on) n.set(r.procurementRequestId, r); else n.delete(r.procurementRequestId); return n; });
  }
  /** Selects the supplier of the first selected row (else of the first selectable row), max 100, one row per variant. */
  protected toggleAll(on: boolean): void {
    if (!on) { this.selected.set(new Map()); return; }
    const sid = this.selectedRows()[0]?.supplier?.supplierId ?? this.selectable()[0]?.supplier?.supplierId;
    const next = new Map<number, ProcurementRequestListItem>();
    const variants = new Set<number>();
    for (const r of this.selectable()) {
      if (r.supplier!.supplierId !== sid || variants.has(r.variantId) || next.size >= MAX_ORDER_LINES) continue;
      variants.add(r.variantId);
      next.set(r.procurementRequestId, r);
    }
    this.selected.set(next);
  }
  protected keepSupplier(supplierId: number): void {
    this.selected.update((s) => new Map([...s].filter(([, r]) => r.supplier?.supplierId === supplierId)));
  }
  /** aria-disabled, not disabled: stays focusable and announces why. */
  protected convert(): void {
    if (!this.convertBlocked()) { this.flash.set(null); this.dialogOpen.set(true); }
  }
  protected onCreated(po: PurchaseOrder): void {
    this.dialogOpen.set(false);
    this.selected.set(new Map());
    this.bus.bump();
    void this.router.navigate(['/tedarik/siparisler', po.purchaseOrderId], { state: { created: po.lines.length } });
  }
  protected onStale(): void {
    this.dialogOpen.set(false);
    this.selected.set(new Map());
    this.flash.set('Liste güncellendi. Seçimi yeniden yapın.');
    void this.load(false);
  }
}
