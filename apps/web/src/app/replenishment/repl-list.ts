import { Location } from '@angular/common';
import { Component, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, REPLENISHMENT_STATUSES, ReplenishmentRequestListItem, ReplenishmentRequestSort } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { OPEN_STATUSES, QUEUE_STATUSES, ReplenishmentStatusComponent, replStatusLabel, triggerLabel } from './repl-common';

export const REPL_PAGE_SIZE = 25;
type St = (typeof REPLENISHMENT_STATUSES)[number];

export const REPL_SORTS: { value: ReplenishmentRequestSort; label: string }[] = [
  { value: '-createdAt', label: 'En yeni' },
  { value: 'createdAt', label: 'En eski' },
  { value: 'status', label: 'Durum A-Z' },
  { value: '-status', label: 'Durum Z-A' },
];
const SORT_VALUES: string[] = REPL_SORTS.map((s) => s.value);
const same = (a: readonly string[], b: readonly string[]) => a.length === b.length && a.every((x) => b.includes(x));

/** Age since creation in Turkish words ("2 gündür"); text only, no escalation. Display only. */
export function ageText(iso: string, now = Date.now()): string {
  const m = Math.max(0, Math.floor((now - Date.parse(iso)) / 60000));
  if (m >= 1440) return `${Math.floor(m / 1440)} gündür`;
  if (m >= 60) return `${Math.floor(m / 60)} saattir`;
  return `${m} dakikadır`;
}

/** `/stok/ikmal`. Multi-select Durum (repeated `status=`); role defaults when `durum` is absent (W09 section 5). */
@Component({ selector: 'app-repl-list', imports: [RouterLink, ReplenishmentStatusComponent], templateUrl: './repl-list.html' })
export class ReplenishmentListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly location = inject(Location);
  private seq = 0;

  protected readonly formatDateTime = formatDateTime;
  protected readonly formatQuantity = formatQuantity;
  protected readonly statusLabel = replStatusLabel;
  protected readonly triggerLabel = triggerLabel;
  protected readonly ageText = ageText;
  protected readonly open = OPEN_STATUSES;
  protected readonly closed: St[] = ['COMPLETED', 'CANCELLED'];
  protected readonly sorts = REPL_SORTS;
  protected readonly state = signal<'loading' | 'ready' | 'empty' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<ReplenishmentRequestListItem[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly selected = signal<St[]>([]);
  protected readonly sort = signal<ReplenishmentRequestSort>('-createdAt');
  protected readonly page = signal(1);
  protected readonly popOpen = signal(false);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / REPL_PAGE_SIZE)));
  private readonly perms = computed(() => this.session.currentUser()?.permissions ?? []);
  protected readonly canEdit = computed(() => this.perms().includes('Replenishment.Edit'));
  protected readonly canFulfil = computed(() => this.perms().includes('Replenishment.Fulfil'));
  protected readonly canReceive = computed(() => this.perms().includes('Replenishment.Receive'));
  /** Segmented value; null when the pair was changed by hand. */
  protected readonly view = computed<'queue' | 'all' | null>(() => {
    if (!this.canFulfil()) return null;
    if (same(this.selected(), QUEUE_STATUSES) && this.sort() === 'createdAt') return 'queue';
    return same(this.selected(), OPEN_STATUSES) && this.sort() === '-createdAt' ? 'all' : null;
  });
  protected readonly pillLabel = computed(() => {
    const s = this.selected();
    if (s.length === 0) return 'Durum';
    if (same(s, OPEN_STATUSES)) return 'Durum: Açık talepler';
    return `Durum: ${replStatusLabel(s[0])}${s.length > 1 ? ` +${s.length - 1}` : ''}`;
  });

  ngOnInit(): void {
    const q = this.route.snapshot.queryParamMap;
    const durum = q.getAll('durum');
    const sirala = q.get('sirala');
    const def = this.canFulfil() ? { s: [...QUEUE_STATUSES], sort: 'createdAt' } : this.canEdit() ? { s: [...OPEN_STATUSES], sort: '-createdAt' } : { s: [] as St[], sort: '-createdAt' };
    const valid = durum.filter((d): d is St => (REPLENISHMENT_STATUSES as readonly string[]).includes(d));
    this.selected.set(this.order(durum.length === 0 ? (def.s as St[]) : durum.includes('tumu') ? [] : valid));
    this.sort.set((sirala && SORT_VALUES.includes(sirala) ? sirala : def.sort) as ReplenishmentRequestSort);
    void this.load();
  }

  private order(s: St[]): St[] {
    return REPLENISHMENT_STATUSES.filter((x) => s.includes(x));
  }

  protected async load(): Promise<void> {
    const seq = ++this.seq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const s = this.selected();
      const r = await this.api.listReplenishmentRequests({ page: this.page(), pageSize: REPL_PAGE_SIZE, sort: this.sort(), status: s.length ? s : undefined });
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

  /** Mirrors the choice to the URL only after the user changed something. */
  private changed(): void {
    this.page.set(1);
    const p = new URLSearchParams();
    for (const d of this.selected().length ? this.selected() : ['tumu']) p.append('durum', d);
    p.set('sirala', this.sort());
    this.location.replaceState(this.location.path().split('?')[0], p.toString());
    void this.load();
  }

  protected isOn(s: St): boolean {
    return this.selected().includes(s);
  }

  protected toggle(s: St): void {
    this.selected.set(this.order(this.isOn(s) ? this.selected().filter((x) => x !== s) : [...this.selected(), s]));
    this.changed();
  }

  protected openOnly(): void {
    this.selected.set([...OPEN_STATUSES]);
    this.changed();
  }

  protected clear(): void {
    this.selected.set([]);
    this.changed();
  }

  protected setView(v: 'queue' | 'all'): void {
    this.selected.set([...(v === 'queue' ? QUEUE_STATUSES : OPEN_STATUSES)]);
    this.sort.set(v === 'queue' ? 'createdAt' : '-createdAt');
    this.changed();
  }

  protected onSort(value: string): void {
    this.sort.set(value as ReplenishmentRequestSort);
    this.changed();
  }

  protected onViewKey(ev: KeyboardEvent): void {
    if (!['ArrowRight', 'ArrowLeft', 'ArrowUp', 'ArrowDown'].includes(ev.key)) return;
    ev.preventDefault();
    this.setView(this.view() === 'queue' ? 'all' : 'queue');
  }

  @HostListener('document:click', ['$event'])
  protected outside(ev: Event): void {
    if (this.popOpen() && ev.target instanceof Element && !ev.target.closest('.status-pop')) this.popOpen.set(false);
  }

  /** Close when focus Tabs out of the popover; null relatedTarget is left to the document click handler. */
  protected popFocusOut(ev: FocusEvent): void {
    const to = ev.relatedTarget;
    if (this.popOpen() && to instanceof Node && !(ev.currentTarget as Element).contains(to)) this.popOpen.set(false);
  }

  protected goToPage(page: number): void {
    this.page.set(Math.min(Math.max(1, page), this.totalPages()));
    void this.load();
  }

  protected onRowClick(event: MouseEvent, id: number): void {
    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    if (event.target instanceof Element && event.target.closest('a, button, input, select, textarea')) return;
    if ((window.getSelection()?.toString() ?? '') !== '') return;
    void this.router.navigate(['/stok/ikmal', id]);
  }
}
