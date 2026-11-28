import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, PurchaseOrderListItem, SupplierSummary } from '@yapi/shared-client';
import { CatalogFailure, describeCatalogFailure } from '../catalog/catalog-common';
import { formatDateOnly, formatDateTime, storeToday } from '../core/format';
import { PO_PAGE_SIZE, PO_PRESETS, PO_PRESET_STATUS, PO_SORT_LABELS, PO_SORT_PARAMS, PoPreset, isOpenPo, poStatusView, shipmentTiming, shipmentView } from './po-common';
import { relativeAge } from './procurement-common';

/** `/tedarik/siparisler`: purchase order list (W12 5). Filter state lives in the URL: durum, tedarikci, sirala, sayfa. */
@Component({ selector: 'app-po-list', imports: [RouterLink], templateUrl: './po-list.html' })
export class PoListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private redirected = false;

  protected readonly presets = PO_PRESETS;
  protected readonly sortLabels = PO_SORT_LABELS;
  protected readonly status = poStatusView;
  protected readonly age = relativeAge;
  protected readonly when = formatDateTime;
  protected readonly shipView = shipmentView;
  protected readonly isOpen = isOpenPo;
  protected readonly dateOnly = formatDateOnly;
  protected readonly today = storeToday();
  protected readonly timing = (o: PurchaseOrderListItem) => shipmentTiming(o.status, o.expectedDeliveryDate, this.today);

  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly items = signal<PurchaseOrderListItem[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly preset = signal<PoPreset>('acik');
  protected readonly supplierId = signal<number | null>(null);
  protected readonly sort = signal('yeni');
  protected readonly page = signal(1);
  protected readonly invalidParam = signal(false);
  protected readonly suppliers = signal<SupplierSummary[]>([]);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / PO_PAGE_SIZE)));
  protected readonly filtered = computed(() => this.preset() !== 'acik' || this.supplierId() !== null);

  ngOnInit(): void {
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((q) => {
      const durum = q.get('durum');
      const sirala = q.get('sirala');
      const sayfa = q.get('sayfa');
      const ted = q.get('tedarikci');
      const okD = durum === null || PO_PRESETS.some((p) => p[0] === durum);
      const okS = sirala === null || sirala in PO_SORT_PARAMS;
      const okP = sayfa === null || /^[1-9]\d{0,5}$/.test(sayfa);
      const okT = ted === null || /^[1-9]\d{0,15}$/.test(ted);
      this.invalidParam.set(!(okD && okS && okP && okT));
      this.preset.set(okD && durum !== null ? (durum as PoPreset) : 'acik');
      this.sort.set(okS && sirala !== null ? sirala : 'yeni');
      this.page.set(okP && sayfa !== null ? Number(sayfa) : 1);
      this.supplierId.set(okT && ted !== null ? Number(ted) : null);
      this.redirected = false;
      void this.load(true);
    });
    // Filter options are a convenience; a failure leaves only "Tümü".
    this.api.listSuppliers({ pageSize: 100, sort: 'name' }).then((p) => this.suppliers.set(p.items), () => undefined);
  }

  protected async load(skeleton = true): Promise<void> {
    const seq = ++this.seq;
    if (skeleton) this.state.set('loading');
    this.failure.set(null);
    try {
      const status = PO_PRESET_STATUS[this.preset()];
      const r = await this.api.listPurchaseOrders({
        page: this.page(), pageSize: PO_PAGE_SIZE, sort: PO_SORT_PARAMS[this.sort()],
        ...(status ? { status } : {}), ...(this.supplierId() !== null ? { supplierId: this.supplierId()! } : {}),
      });
      if (seq !== this.seq) return;
      if (r.items.length === 0 && r.totalCount > 0 && this.page() > 1 && !this.redirected) {
        this.redirected = true;
        this.nav({ sayfa: String(Math.ceil(r.totalCount / PO_PAGE_SIZE)) });
        return;
      }
      this.items.set(r.items);
      this.totalCount.set(r.totalCount);
      this.state.set('ready');
    } catch (error) {
      if (seq !== this.seq) return;
      const f = describeCatalogFailure(error);
      this.failure.set({ ...f, message: f.kind === 'forbidden' ? 'Bu sayfayı görüntüleme yetkiniz yok.' : 'Siparişler yüklenemedi.' });
      this.state.set('error');
    }
  }

  protected nav(params: Record<string, string | null>): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: params, queryParamsHandling: 'merge', replaceUrl: true });
  }
  protected setPreset(p: PoPreset): void { this.nav({ durum: p === 'acik' ? null : p, sayfa: null }); }
  protected setSort(v: string): void { this.nav({ sirala: v === 'yeni' ? null : v, sayfa: null }); }
  protected setSupplier(v: string): void { this.nav({ tedarikci: v === '' ? null : v, sayfa: null }); }
  protected goToPage(p: number): void { this.nav({ sayfa: p <= 1 ? null : String(Math.min(p, this.totalPages())) }); }
  protected clearFilters(): void { this.nav({ durum: null, tedarikci: null, sayfa: null }); }
  protected onPresetKey(event: KeyboardEvent): void {
    const d = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : event.key === 'ArrowLeft' || event.key === 'ArrowUp' ? -1 : 0;
    if (!d) return;
    event.preventDefault();
    this.setPreset(PO_PRESETS[(PO_PRESETS.findIndex((p) => p[0] === this.preset()) + d + PO_PRESETS.length) % PO_PRESETS.length][0]);
  }
}
