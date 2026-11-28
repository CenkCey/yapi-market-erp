import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import {
  ApiClient,
  BrandListItem,
  CategoryListItem,
  ListOptionsQuery,
  ListVariantsQuery,
  Page,
  ProductVariantListItem,
  VariantSort,
} from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatTry } from '../core/format';
import { SessionService } from '../core/session.service';
import {
  ActiveFilter,
  DEFAULT_LIST_STATE,
  ListQueryState,
  PAGE_SIZES,
  ProductListContext,
  isCanonical,
  parseListQuery,
  stateKey,
  toQueryParams,
} from './list-query';

export type ListState = 'loading' | 'ready' | 'empty' | 'error';
export { PAGE_SIZES };
export type { ActiveFilter };

export const SORT_OPTIONS: { value: VariantSort; label: string }[] = [
  { value: 'productFamilyName', label: 'Ürün adı (A-Z)' },
  { value: '-productFamilyName', label: 'Ürün adı (Z-A)' },
  { value: 'sku', label: 'SKU (A-Z)' },
  { value: '-sku', label: 'SKU (Z-A)' },
  { value: 'variantId', label: 'Varyant No (artan)' },
  { value: '-variantId', label: 'Varyant No (azalan)' },
  { value: 'salesPrice', label: 'Fiyat (artan)' },
  { value: '-salesPrice', label: 'Fiyat (azalan)' },
];

/** Contract maximum page size for the option lists, and a safety cap on the number of pages fetched. */
const OPTION_PAGE_SIZE = 100;
const OPTION_MAX_PAGES = 50;

@Component({
  selector: 'app-product-list',
  imports: [RouterLink],
  templateUrl: './product-list.html',
})
export class ProductListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private readonly context = inject(ProductListContext);

  protected readonly sortOptions = SORT_OPTIONS;
  protected readonly pageSizes = PAGE_SIZES;
  protected readonly formatTry = formatTry;

  protected readonly state = signal<ListState>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<ProductVariantListItem[]>([]);
  protected readonly totalCount = signal(0);

  protected readonly page = signal(1);
  protected readonly pageSize = signal<number>(DEFAULT_LIST_STATE.pageSize);
  protected readonly sort = signal<VariantSort>(DEFAULT_LIST_STATE.sort);
  protected readonly categoryId = signal<number | undefined>(undefined);
  protected readonly brandId = signal<number | undefined>(undefined);
  protected readonly activeFilter = signal<ActiveFilter>('all');

  protected readonly categories = signal<CategoryListItem[]>([]);
  protected readonly brands = signal<BrandListItem[]>([]);
  protected readonly optionsLoaded = signal(false);
  protected readonly optionsFailed = signal(false);
  protected readonly optionsTruncated = signal(false);

  /** A URL may reference an id that is not among the loaded options; keep the select truthful. */
  protected readonly categoryMissing = computed(() => {
    const id = this.categoryId();
    return id !== undefined && !this.categories().some((c) => c.categoryId === id);
  });
  protected readonly brandMissing = computed(() => {
    const id = this.brandId();
    return id !== undefined && !this.brands().some((b) => b.brandId === id);
  });

  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / this.pageSize())));
  protected readonly rangeText = computed(() => {
    const total = this.totalCount();
    if (total === 0) {
      return '0 kayıt';
    }
    const from = (this.page() - 1) * this.pageSize() + 1;
    const to = Math.min(total, from + this.items().length - 1);
    return `${from}-${to} / ${total} kayıt`;
  });

  private appliedKey: string | null = null;
  private loadSeq = 0;

  ngOnInit(): void {
    // Invalidate in-flight loads on destroy so a late response cannot navigate or set state.
    this.destroyRef.onDestroy(() => this.loadSeq++);
    void this.loadOptions();
    // Single source of truth is the URL: every emission (init, user change, Back/Forward) re-applies the state.
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const next = parseListQuery(map);
      if (!isCanonical(map, next)) {
        // Remove the bad value from the URL without adding a history entry; the resulting emission is a no-op.
        void this.router.navigate([], { relativeTo: this.route, queryParams: toQueryParams(next), replaceUrl: true });
      }
      this.context.params = toQueryParams(next);
      const key = stateKey(next);
      if (key === this.appliedKey) {
        return;
      }
      this.appliedKey = key;
      this.categoryId.set(next.categoryId);
      this.brandId.set(next.brandId);
      this.activeFilter.set(next.activeFilter);
      this.sort.set(next.sort);
      this.page.set(next.page);
      this.pageSize.set(next.pageSize);
      void this.load();
    });
  }

  protected currentState(): ListQueryState {
    return {
      categoryId: this.categoryId(),
      brandId: this.brandId(),
      activeFilter: this.activeFilter(),
      sort: this.sort(),
      page: this.page(),
      pageSize: this.pageSize(),
    };
  }

  protected buildQuery(): ListVariantsQuery {
    const filter = this.activeFilter();
    return {
      page: this.page(),
      pageSize: this.pageSize(),
      sort: this.sort(),
      categoryId: this.categoryId(),
      brandId: this.brandId(),
      isActive: filter === 'all' ? undefined : filter === 'active',
    };
  }

  protected async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const result = await this.api.listVariants(this.buildQuery());
      if (seq !== this.loadSeq) {
        return; // a newer URL state superseded this request
      }
      // A page past the end (stale link, or the data shrank): go to the last page, replacing the bad history entry.
      if (result.items.length === 0 && result.totalCount > 0) {
        const last = Math.max(1, Math.ceil(result.totalCount / this.pageSize()));
        if (this.page() > 1 && last < this.page()) {
          this.totalCount.set(result.totalCount);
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
        // Inconsistent server answer (no rows although a total exists): never render it as a ready, empty table.
        this.failLoad();
        return;
      }
      this.items.set(result.items);
      this.totalCount.set(result.totalCount);
      this.state.set(result.items.length === 0 && result.totalCount === 0 ? 'empty' : 'ready');
    } catch (error) {
      if (seq !== this.loadSeq) {
        return;
      }
      this.failure.set(describeFailure(error));
      this.state.set('error');
    }
  }

  private failLoad(): void {
    this.failure.set({ kind: 'other', message: 'Ürün listesi bu sayfa için yüklenemedi. Tekrar deneyin.', fieldErrors: {} });
    this.state.set('error');
  }

  private async loadAll<T>(
    fetchPage: (query: ListOptionsQuery) => Promise<Page<T>>,
  ): Promise<{ items: T[]; truncated: boolean }> {
    const items: T[] = [];
    for (let pageNo = 1; pageNo <= OPTION_MAX_PAGES; pageNo++) {
      const result = await fetchPage({ page: pageNo, pageSize: OPTION_PAGE_SIZE, sort: 'name' });
      items.push(...result.items);
      if (result.items.length === 0 || items.length >= result.totalCount) {
        return { items, truncated: false };
      }
    }
    return { items, truncated: true };
  }

  private async loadOptions(): Promise<void> {
    // Independent loads: a failing brands call must not discard categories that loaded (and vice versa).
    const [categories, brands] = await Promise.allSettled([
      this.loadAll((q) => this.api.listCategories(q)),
      this.loadAll((q) => this.api.listBrands(q)),
    ]);
    let truncated = false;
    if (categories.status === 'fulfilled') {
      this.categories.set(categories.value.items);
      truncated ||= categories.value.truncated;
    }
    if (brands.status === 'fulfilled') {
      this.brands.set(brands.value.items);
      truncated ||= brands.value.truncated;
    }
    this.optionsTruncated.set(truncated);
    // Filters are optional; the list itself reports auth errors.
    this.optionsFailed.set(categories.status === 'rejected' || brands.status === 'rejected');
    this.optionsLoaded.set(categories.status === 'fulfilled' && brands.status === 'fulfilled');
  }

  protected navigateTo(next: ListQueryState, replaceUrl = false): Promise<boolean> {
    return this.router.navigate([], { relativeTo: this.route, queryParams: toQueryParams(next), replaceUrl });
  }

  protected applyFilter(change: (s: ListQueryState) => void): void {
    const next = this.currentState();
    change(next);
    next.page = 1;
    void this.navigateTo(next);
  }

  protected onCategory(value: string): void {
    this.applyFilter((s) => (s.categoryId = value ? Number(value) : undefined));
  }

  protected onBrand(value: string): void {
    this.applyFilter((s) => (s.brandId = value ? Number(value) : undefined));
  }

  protected onActive(value: string): void {
    this.applyFilter((s) => (s.activeFilter = value as ActiveFilter));
  }

  protected onSort(value: string): void {
    this.applyFilter((s) => (s.sort = value as VariantSort));
  }

  protected onPageSize(value: string): void {
    this.applyFilter((s) => (s.pageSize = Math.min(100, Number(value))));
  }

  protected resetFilters(): void {
    this.applyFilter((s) => {
      s.categoryId = undefined;
      s.brandId = undefined;
      s.activeFilter = 'all';
    });
  }

  protected goToPage(page: number): Promise<boolean> {
    const target = Math.min(Math.max(1, page), this.totalPages());
    return this.navigateTo({ ...this.currentState(), page: target });
  }

  /**
   * Whole-row click is a pointer enhancement only: the real <a routerLink> in the name cell remains the
   * keyboard / assistive-technology control. Clicks that the browser or another control should handle are ignored.
   */
  protected onRowClick(event: MouseEvent, variantId: number): void {
    if (
      event.defaultPrevented ||
      event.button !== 0 ||
      event.ctrlKey || event.metaKey || event.shiftKey || event.altKey
    ) {
      return;
    }
    const target = event.target;
    if (target instanceof Element && target.closest('a, button, input, select, textarea, label, summary, [role="button"]')) {
      return; // the link navigates itself (no double navigation); other controls keep their own behaviour
    }
    if (typeof window !== 'undefined' && (window.getSelection()?.toString() ?? '') !== '') {
      return; // the user is selecting text
    }
    void this.router.navigate(['/urunler', variantId]);
  }

  protected get hasFilters(): boolean {
    return this.categoryId() !== undefined || this.brandId() !== undefined || this.activeFilter() !== 'all';
  }
}
