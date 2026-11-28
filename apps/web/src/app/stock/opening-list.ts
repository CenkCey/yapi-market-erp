import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, OpeningBalanceListItem, OpeningBalanceSort } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { SessionService } from '../core/session.service';
import { OpeningStatusBadgeComponent } from './opening-status-badge';
import {
  OPENING_PAGE_SIZE,
  OpeningQueryState,
  OpeningStatusFilter,
  isCanonicalOpening,
  parseOpeningQuery,
  toOpeningParams,
} from './opening-query';

export type OpeningListState = 'loading' | 'ready' | 'empty' | 'error';
export type OpeningSortColumn = 'openingBalanceId' | 'status' | 'createdAt';

@Component({
  selector: 'app-opening-list',
  imports: [RouterLink, OpeningStatusBadgeComponent],
  templateUrl: './opening-list.html',
})
export class OpeningListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private readonly session = inject(SessionService);

  protected readonly formatDateTime = formatDateTime;
  protected readonly skeletonRows = [1, 2, 3, 4];
  protected readonly state = signal<OpeningListState>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<OpeningBalanceListItem[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly status = signal<OpeningStatusFilter>('all');
  protected readonly sort = signal<OpeningBalanceSort>('-createdAt');
  protected readonly page = signal(1);

  /** UI convenience only; the backend authorises creation. */
  protected readonly canPost = computed(() => !!this.session.currentUser()?.permissions.includes('OpeningBalance.Post'));
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / OPENING_PAGE_SIZE)));
  protected readonly rangeText = computed(() => {
    const total = this.totalCount();
    if (total === 0) return '0 belge';
    const from = (this.page() - 1) * OPENING_PAGE_SIZE + 1;
    return `${from}-${from + this.items().length - 1} / ${total} belge`;
  });

  private appliedKey: string | null = null;
  private loadSeq = 0;

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => this.loadSeq++);
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const next = parseOpeningQuery(map);
      if (!isCanonicalOpening(map, next)) {
        void this.router.navigate([], { relativeTo: this.route, queryParams: toOpeningParams(next), replaceUrl: true });
      }
      const key = JSON.stringify(next);
      if (key === this.appliedKey) return;
      this.appliedKey = key;
      this.status.set(next.status);
      this.sort.set(next.sort);
      this.page.set(next.page);
      void this.load();
    });
  }

  protected async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const filter = this.status();
      const result = await this.api.listOpeningBalances({
        page: this.page(),
        pageSize: OPENING_PAGE_SIZE,
        sort: this.sort(),
        status: filter === 'all' ? undefined : filter,
      });
      if (seq !== this.loadSeq) return;
      if (result.items.length === 0 && result.totalCount > 0) {
        // A page past the end: go to the last page (replacing the stale history entry); anything else is an inconsistent answer.
        const last = Math.max(1, Math.ceil(result.totalCount / OPENING_PAGE_SIZE));
        if (this.page() > last) {
          await this.navigateTo({ ...this.currentState(), page: last }, true);
          return;
        }
        this.fail('Belgeler bu sayfa için yüklenemedi. Tekrar deneyin.');
        return;
      }
      this.items.set(result.items);
      this.totalCount.set(result.totalCount);
      this.state.set(result.items.length === 0 ? 'empty' : 'ready');
    } catch (error) {
      if (seq !== this.loadSeq) return;
      this.failure.set(describeFailure(error));
      this.state.set('error');
    }
  }

  private fail(message: string): void {
    this.failure.set({ kind: 'other', message, fieldErrors: {} });
    this.state.set('error');
  }

  protected currentState(): OpeningQueryState {
    return { status: this.status(), sort: this.sort(), page: this.page() };
  }

  protected navigateTo(next: OpeningQueryState, replaceUrl = false): Promise<boolean> {
    return this.router.navigate([], { relativeTo: this.route, queryParams: toOpeningParams(next), replaceUrl });
  }

  protected onStatus(value: string): void {
    void this.navigateTo({ ...this.currentState(), status: value as OpeningStatusFilter, page: 1 });
  }

  protected resetFilters(): void {
    void this.navigateTo({ ...this.currentState(), status: 'all', page: 1 });
  }

  protected onSortColumn(column: OpeningSortColumn): void {
    const sort = this.sort() === column ? (`-${column}` as OpeningBalanceSort) : column;
    void this.navigateTo({ ...this.currentState(), sort, page: 1 });
  }

  protected ariaSort(column: OpeningSortColumn): 'ascending' | 'descending' | null {
    const sort = this.sort();
    return sort === column ? 'ascending' : sort === `-${column}` ? 'descending' : null;
  }

  protected goToPage(page: number): Promise<boolean> {
    return this.navigateTo({ ...this.currentState(), page: Math.min(Math.max(1, page), this.totalPages()) });
  }
}
