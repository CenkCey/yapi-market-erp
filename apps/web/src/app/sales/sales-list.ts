import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, SaleListItem } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { SessionService } from '../core/session.service';
import { SaleStatusBadgeComponent } from './sale-status-badge';
import { SalesRange, parseSalesRange, salesRangeQuery } from './sales-range';

export const SALES_PAGE_SIZE = 25;

@Component({
  selector: 'app-sales-list',
  imports: [RouterLink, SaleStatusBadgeComponent],
  templateUrl: './sales-list.html',
})
export class SalesListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private rangeKey: string | null = null;

  protected readonly formatDateTime = formatDateTime;
  protected readonly state = signal<'loading' | 'ready' | 'empty' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<SaleListItem[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly status = signal<'all' | 'COMPLETED' | 'CANCELLED'>('all');
  protected readonly page = signal(1);
  protected readonly range = signal<SalesRange>({ from: undefined, to: undefined });
  protected readonly rangeError = signal<string | null>(null);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / SALES_PAGE_SIZE)));
  protected readonly canCreate = computed(() => !!this.session.currentUser()?.permissions.includes('Sales.Create'));

  ngOnInit(): void {
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const r = parseSalesRange(map);
      const key = JSON.stringify(r);
      if (key === this.rangeKey) return;
      this.rangeKey = key;
      this.range.set(r);
      this.rangeError.set(null);
      this.page.set(1);
      void this.load();
    });
  }

  protected async load(): Promise<void> {
    const seq = ++this.seq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const filter = this.status();
      const r = await this.api.listSales({ page: this.page(), pageSize: SALES_PAGE_SIZE, sort: '-createdAt', status: filter === 'all' ? undefined : filter, ...salesRangeQuery(this.range()) });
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

  /** Whole-row hit area; the real link keeps its own navigation. */
  protected onRowClick(event: MouseEvent, saleId: number): void {
    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    if (event.target instanceof Element && event.target.closest('a, button, input, select, textarea')) return;
    if ((window.getSelection()?.toString() ?? '') !== '') return;
    void this.router.navigate(['/satis', saleId]);
  }

  protected onStatus(value: string): void {
    this.status.set(value as 'all' | 'COMPLETED' | 'CANCELLED');
    this.page.set(1);
    void this.load();
  }

  protected goToPage(page: number): void {
    this.page.set(Math.min(Math.max(1, page), this.totalPages()));
    void this.load();
  }

  /** Date pills: a valid pair is written to the URL (the list reloads from it); a reversed pair is a field error. */
  protected onDate(which: 'from' | 'to', value: string): void {
    const next = { ...this.range(), [which]: value || undefined };
    if (next.from && next.to && next.to < next.from) { this.rangeError.set('Bitiş tarihi başlangıçtan önce olamaz.'); return; }
    this.rangeError.set(null);
    void this.router.navigate([], { relativeTo: this.route, queryParams: { from: next.from ?? null, to: next.to ?? null } });
  }

  protected clearRange(): void {
    this.rangeError.set(null);
    void this.router.navigate([], { relativeTo: this.route, queryParams: { from: null, to: null } });
  }
}
