import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, STOCK_COUNT_STATUSES, StockCountListItem } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { SessionService } from '../core/session.service';
import { CountStatusBadgeComponent, statusLabel } from './count-common';

export const COUNTS_PAGE_SIZE = 25;
type Filter = 'all' | (typeof STOCK_COUNT_STATUSES)[number];

@Component({ selector: 'app-count-list', imports: [RouterLink, CountStatusBadgeComponent], templateUrl: './count-list.html' })
export class StockCountListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private seq = 0;

  protected readonly formatDateTime = formatDateTime;
  protected readonly statusLabel = statusLabel;
  protected readonly statuses = STOCK_COUNT_STATUSES;
  protected readonly state = signal<'loading' | 'ready' | 'empty' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<StockCountListItem[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly status = signal<Filter>('all');
  protected readonly page = signal(1);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / COUNTS_PAGE_SIZE)));
  private readonly perms = computed(() => this.session.currentUser()?.permissions ?? []);
  protected readonly canCreate = computed(() => this.perms().includes('Stock.Count.Shelf') || this.perms().includes('Stock.Count.Warehouse'));
  protected readonly isApprover = computed(() => this.perms().includes('Stock.Adjust.Approve'));

  ngOnInit(): void {
    const q = this.route.snapshot.queryParamMap.get('durum');
    this.status.set(q && (STOCK_COUNT_STATUSES as readonly string[]).includes(q) ? (q as Filter) : this.isApprover() ? 'SUBMITTED' : 'all');
    void this.load();
  }

  protected async load(): Promise<void> {
    const seq = ++this.seq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const filter = this.status();
      const r = await this.api.listStockCounts({ page: this.page(), pageSize: COUNTS_PAGE_SIZE, sort: '-createdAt', status: filter === 'all' ? undefined : filter });
      if (seq !== this.seq) return;
      this.items.set(r.items);
      this.totalCount.set(r.totalCount);
      this.state.set(r.items.length === 0 ? 'empty' : 'ready');
    } catch (e) {
      if (seq !== this.seq) return;
      this.failure.set(describeFailure(e));
      this.state.set('error');
    }
  }

  protected onStatus(value: string): void {
    this.status.set(value as Filter);
    this.page.set(1);
    void this.load();
  }

  protected goToPage(page: number): void {
    this.page.set(Math.min(Math.max(1, page), this.totalPages()));
    void this.load();
  }

  protected onRowClick(event: MouseEvent, id: number): void {
    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    if (event.target instanceof Element && event.target.closest('a, button, input, select, textarea')) return;
    if ((window.getSelection()?.toString() ?? '') !== '') return;
    void this.router.navigate(['/stok/sayim', id]);
  }
}
