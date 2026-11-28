import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, BelowMinimumKind, CategoryListItem, StockBalanceItem, StockBalanceSort, StockBalancesQuery } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatQuantity, isZeroQuantity, locationShare } from '../core/quantity';
import { ActiveFilter } from '../products/list-query';
import {
  STOCK_PAGE_SIZE,
  StockQueryState,
  StockView,
  isCanonicalStock,
  parseStockQuery,
  toStockParams,
} from './stock-query';

export type StockListState = 'loading' | 'ready' | 'empty' | 'error';

/** Header sort columns and their contract sort keys (SKU is reachable only through the narrow-screen select). */
export type SortColumn = 'productFamilyName' | 'variantId' | 'shelfOnHand' | 'warehouseOnHand' | 'totalOnHand';

export const STOCK_SORT_OPTIONS: { value: StockBalanceSort; label: string }[] = [
  { value: 'productFamilyName', label: 'Ürün adı (A-Z)' },
  { value: '-productFamilyName', label: 'Ürün adı (Z-A)' },
  { value: 'sku', label: 'SKU (A-Z)' },
  { value: '-sku', label: 'SKU (Z-A)' },
  { value: 'variantId', label: 'Varyant No (artan)' },
  { value: '-variantId', label: 'Varyant No (azalan)' },
  { value: 'shelfOnHand', label: 'Raf (artan)' },
  { value: '-shelfOnHand', label: 'Raf (azalan)' },
  { value: 'warehouseOnHand', label: 'Depo (artan)' },
  { value: '-warehouseOnHand', label: 'Depo (azalan)' },
  { value: 'totalOnHand', label: 'Toplam (artan)' },
  { value: '-totalOnHand', label: 'Toplam (azalan)' },
];

export interface BalanceRow {
  item: StockBalanceItem;
  shelfPct: number;
  warehousePct: number;
  transitPct: number;
  empty: boolean;
  caption: string;
  /** Caption is emphasised ("Rafta yok", "Stok yok"). */
  strong: boolean;
  ariaLabel: string;
}

function toRow(item: StockBalanceItem): BalanceRow {
  const { shelf, warehouse, inTransit, total } = item.stock;
  const share = locationShare(shelf.onHand, warehouse.onHand, inTransit.onHand, total);
  const base = { item, shelfPct: share.shelf, warehousePct: share.warehouse, transitPct: share.transit };
  if (share.kind === 'none') {
    return { ...base, empty: true, caption: 'Stok yok', strong: true, ariaLabel: 'Stok yok' };
  }
  if (share.kind === 'no-shelf') {
    const onlyWarehouse = share.transit === 0;
    return {
      ...base, empty: false, caption: 'Rafta yok', strong: true,
      ariaLabel: onlyWarehouse ? 'Rafta yok, tamamı depoda' : `Rafta yok, depoda yüzde ${share.warehouse}, yolda yüzde ${share.transit}`,
    };
  }
  const transit = share.transit > 0 ? `, yolda yüzde ${share.transit}` : '';
  return {
    ...base, empty: false, caption: `%${share.shelf} rafta`, strong: false,
    ariaLabel: `Rafta yüzde ${share.shelf}, depoda yüzde ${share.warehouse}${transit}`,
  };
}

const OPTION_PAGE_SIZE = 100;
const OPTION_MAX_PAGES = 50;

@Component({
  selector: 'app-stock-balances',
  imports: [RouterLink],
  templateUrl: './stock-balances.html',
})
export class StockBalancesComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly sortOptions = STOCK_SORT_OPTIONS;
  protected readonly formatQuantity = formatQuantity;
  protected readonly isZero = isZeroQuantity;
  protected readonly skeletonRows = [1, 2, 3, 4, 5, 6];

  protected readonly state = signal<StockListState>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly rows = signal<BalanceRow[]>([]);
  protected readonly totalCount = signal(0);

  protected readonly page = signal(1);
  protected readonly sort = signal<StockBalanceSort>('variantId');
  protected readonly categoryId = signal<number | undefined>(undefined);
  protected readonly activeFilter = signal<ActiveFilter>('all');
  protected readonly view = signal<StockView>('summary');
  protected readonly belowMinimum = signal<BelowMinimumKind | undefined>(undefined);
  protected readonly belowLabel = computed(() => (this.belowMinimum() === 'shelf' ? 'Raf eşiğinin altında' : 'Depo eşiğinin altında'));

  protected readonly categories = signal<CategoryListItem[]>([]);
  protected readonly optionsFailed = signal(false);
  protected readonly optionsTruncated = signal(false);

  /** A URL may reference an id that is not among the loaded options; keep the select truthful. */
  protected readonly categoryMissing = computed(() => {
    const id = this.categoryId();
    return id !== undefined && !this.categories().some((c) => c.categoryId === id);
  });
  protected readonly hasFilters = computed(() => this.categoryId() !== undefined || this.activeFilter() !== 'all' || this.belowMinimum() !== undefined);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / STOCK_PAGE_SIZE)));
  protected readonly rangeText = computed(() => {
    const total = this.totalCount();
    if (total === 0) {
      return '0 kayıt';
    }
    const from = (this.page() - 1) * STOCK_PAGE_SIZE + 1;
    return `${from}-${from + this.rows().length - 1} / ${total} kayıt`;
  });
  protected readonly sortLabel = computed(() => STOCK_SORT_OPTIONS.find((o) => o.value === this.sort())?.label ?? '');

  private appliedKey: string | null = null;
  private appliedDataKey: string | null = null;
  private loadSeq = 0;

  ngOnInit(): void {
    // Invalidate in-flight loads on destroy so a late response cannot navigate or set state.
    this.destroyRef.onDestroy(() => this.loadSeq++);
    void this.loadCategories();
    // Single source of truth is the URL: every emission (init, user change, Back/Forward) re-applies the state.
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const next = parseStockQuery(map);
      if (!isCanonicalStock(map, next)) {
        void this.router.navigate([], { relativeTo: this.route, queryParams: toStockParams(next), replaceUrl: true });
      }
      const key = JSON.stringify(next);
      if (key === this.appliedKey) {
        return;
      }
      // The view switch only changes the presentation: no reload when only the view differs.
      const { view: _view, ...data } = next;
      const dataKey = JSON.stringify(data);
      const reload = dataKey !== this.appliedDataKey;
      this.appliedKey = key;
      this.appliedDataKey = dataKey;
      this.categoryId.set(next.categoryId);
      this.activeFilter.set(next.activeFilter);
      this.sort.set(next.sort);
      this.page.set(next.page);
      this.view.set(next.view);
      this.belowMinimum.set(next.belowMinimum);
      if (reload) {
        void this.load();
      }
    });
  }

  protected currentState(): StockQueryState {
    return {
      categoryId: this.categoryId(),
      activeFilter: this.activeFilter(),
      sort: this.sort(),
      page: this.page(),
      view: this.view(),
      belowMinimum: this.belowMinimum(),
    };
  }

  protected buildQuery(): StockBalancesQuery {
    const filter = this.activeFilter();
    return {
      page: this.page(),
      pageSize: STOCK_PAGE_SIZE,
      sort: this.sort(),
      categoryId: this.categoryId(),
      isActive: filter === 'all' ? undefined : filter === 'active',
      belowMinimum: this.belowMinimum(),
    };
  }

  protected async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const result = await this.api.getStockBalances(this.buildQuery());
      if (seq !== this.loadSeq) {
        return; // a newer URL state superseded this request
      }
      // A page past the end (stale link, or the data shrank): go to the last page, replacing the bad history entry.
      if (result.items.length === 0 && result.totalCount > 0) {
        const last = Math.max(1, Math.ceil(result.totalCount / STOCK_PAGE_SIZE));
        if (this.page() > 1 && last < this.page()) {
          let navigated = false;
          try {
            navigated = await this.navigateTo({ ...this.currentState(), page: last }, true);
          } catch {
            navigated = false;
          }
          if (seq === this.loadSeq && !navigated) {
            this.failLoad();
          }
          return;
        }
        // Inconsistent server answer: never render it as a ready, empty table.
        this.failLoad();
        return;
      }
      this.rows.set(result.items.map(toRow));
      this.totalCount.set(result.totalCount);
      this.state.set(result.items.length === 0 ? 'empty' : 'ready');
    } catch (error) {
      if (seq !== this.loadSeq) {
        return;
      }
      this.failure.set(describeFailure(error));
      this.state.set('error');
    }
  }

  private failLoad(): void {
    this.failure.set({ kind: 'other', message: 'Stok durumu bu sayfa için yüklenemedi. Tekrar deneyin.', fieldErrors: {} });
    this.state.set('error');
  }

  private async loadCategories(): Promise<void> {
    try {
      const items: CategoryListItem[] = [];
      let truncated = true;
      for (let pageNo = 1; pageNo <= OPTION_MAX_PAGES; pageNo++) {
        const result = await this.api.listCategories({ page: pageNo, pageSize: OPTION_PAGE_SIZE, sort: 'name' });
        items.push(...result.items);
        if (result.items.length === 0 || items.length >= result.totalCount) {
          truncated = false;
          break;
        }
      }
      this.categories.set(items);
      this.optionsTruncated.set(truncated);
    } catch {
      // Filters are optional; the list itself reports auth errors.
      this.optionsFailed.set(true);
    }
  }

  protected navigateTo(next: StockQueryState, replaceUrl = false): Promise<boolean> {
    return this.router.navigate([], { relativeTo: this.route, queryParams: toStockParams(next), replaceUrl });
  }

  private applyFilter(change: (s: StockQueryState) => void): void {
    const next = this.currentState();
    change(next);
    next.page = 1;
    void this.navigateTo(next);
  }

  protected onCategory(value: string): void {
    this.applyFilter((s) => (s.categoryId = value ? Number(value) : undefined));
  }

  protected onActive(value: string): void {
    this.applyFilter((s) => (s.activeFilter = value as ActiveFilter));
  }

  protected onSortSelect(value: string): void {
    this.applyFilter((s) => (s.sort = value as StockBalanceSort));
  }

  /** Header sort button: first click ascending, second descending. */
  protected onSortColumn(column: SortColumn): void {
    this.applyFilter((s) => (s.sort = s.sort === column ? (`-${column}` as StockBalanceSort) : column));
  }

  protected ariaSort(column: SortColumn): 'ascending' | 'descending' | null {
    const sort = this.sort();
    return sort === column ? 'ascending' : sort === `-${column}` ? 'descending' : null;
  }

  protected setView(view: StockView): void {
    if (view !== this.view()) {
      void this.navigateTo({ ...this.currentState(), view });
    }
  }

  protected resetFilters(): void {
    this.applyFilter((s) => {
      s.categoryId = undefined;
      s.activeFilter = 'all';
      s.belowMinimum = undefined;
    });
  }

  protected clearBelow(): void {
    this.applyFilter((s) => (s.belowMinimum = undefined));
  }

  /** Server-supplied on-hand / minimum pairs for the summary row. Warning colour only for the kind the server filtered on (never recomputed here). */
  protected pairs(i: StockBalanceItem): { text: string; warn: boolean }[] {
    const below = this.belowMinimum();
    const out: { text: string; warn: boolean }[] = [];
    if (i.shelfMinimum != null) out.push({ text: `Raf ${formatQuantity(i.stock.shelf.onHand)} / min ${formatQuantity(i.shelfMinimum)}`, warn: below === 'shelf' });
    if (i.warehouseMinimum != null) out.push({ text: `Depo hesaplanan ${formatQuantity(i.warehouseProjected)} / min ${formatQuantity(i.warehouseMinimum)}`, warn: below === 'warehouse' });
    return out;
  }

  protected min = (q: string | null): string => (q == null ? '–' : formatQuantity(q));

  protected goToPage(page: number): Promise<boolean> {
    const target = Math.min(Math.max(1, page), this.totalPages());
    return this.navigateTo({ ...this.currentState(), page: target });
  }

  /** Whole-row click is a pointer enhancement only; the real <a routerLink> stays the keyboard / AT control. */
  protected onRowClick(event: MouseEvent, variantId: number): void {
    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      return;
    }
    const target = event.target;
    if (target instanceof Element && target.closest('a, button, input, select, textarea, label, summary, [role="button"]')) {
      return;
    }
    if (typeof window !== 'undefined' && (window.getSelection()?.toString() ?? '') !== '') {
      return;
    }
    void this.router.navigate(['/urunler', variantId]);
  }
}
