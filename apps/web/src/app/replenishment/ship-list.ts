import { Location } from '@angular/common';
import { Component, HostListener, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiClient, ReplenishmentShipmentDetail, ReplenishmentShipmentSort } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { formatQuantity, toMillis } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { Notice, ShipmentStatusComponent, shipStatusView } from './repl-common';
import { ageText } from './repl-list';
import { ShipDialogMode, ShipOutcome, ShipmentDialogComponent } from './ship-dialog';

export const SHIP_PAGE_SIZE = 25;
type St = 'IN_TRANSIT' | 'RECEIVED' | 'DISCREPANCY' | 'RESOLVED';
type Lane = 'yolda' | 'fark' | 'tumu';
const ALL: St[] = ['IN_TRANSIT', 'DISCREPANCY', 'RECEIVED', 'RESOLVED'];
const SLUG: Record<string, St> = { yolda: 'IN_TRANSIT', fark: 'DISCREPANCY', alindi: 'RECEIVED', cozuldu: 'RESOLVED' };
const SORTS: { value: ReplenishmentShipmentSort; label: string }[] = [
  { value: '-shippedAt', label: 'En yeni sevk' },
  { value: 'shippedAt', label: 'En eski sevk' },
  { value: 'status', label: 'Durum A-Z' },
  { value: '-status', label: 'Durum Z-A' },
];
const SORT_VALUES: string[] = SORTS.map((s) => s.value);
const posInt = (v: string | null): number | null => (v !== null && /^\d{1,9}$/.test(v) && Number(v) > 0 ? Number(v) : null);

/** `/stok/teslimler`: in-transit work for the shelf, discrepancy work for the manager (W10 section 5). Server owns every state and number. */
@Component({ selector: 'app-ship-list', imports: [RouterLink, ShipmentStatusComponent, ShipmentDialogComponent], templateUrl: './ship-list.html' })
export class ShipmentListComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly location = inject(Location);
  private seq = 0;
  private flashTimer: ReturnType<typeof setTimeout> | undefined;
  private hlTimer: ReturnType<typeof setTimeout> | undefined;

  protected readonly formatDateTime = formatDateTime;
  protected readonly formatQuantity = formatQuantity;
  protected readonly ageText = ageText;
  protected readonly status = shipStatusView;
  protected readonly sorts = SORTS;
  protected readonly durumOptions: St[] = ['IN_TRANSIT', 'DISCREPANCY', 'RECEIVED', 'RESOLVED'];
  protected readonly state = signal<'loading' | 'ready' | 'empty' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<ReplenishmentShipmentDetail[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly counts = signal<{ yolda: number | null; fark: number | null }>({ yolda: null, fark: null });
  protected readonly lane = signal<Lane>('tumu');
  protected readonly statuses = signal<St[]>([]);
  protected readonly sort = signal<ReplenishmentShipmentSort>('-shippedAt');
  protected readonly page = signal(1);
  protected readonly requestId = signal<number | null>(null);
  protected readonly variantId = signal<number | null>(null);
  protected readonly popOpen = signal(false);
  protected readonly dropped = signal(false);
  protected readonly flashMsg = signal<Notice | null>(null);
  protected readonly highlight = signal<number | null>(null);
  protected readonly forbiddenNow = signal(false);
  protected readonly dlg = signal<{ s: ReplenishmentShipmentDetail; mode: ShipDialogMode } | null>(null);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / SHIP_PAGE_SIZE)));
  private readonly perms = computed(() => this.session.currentUser()?.permissions ?? []);
  protected readonly canReceive = computed(() => this.perms().includes('Replenishment.Receive') && !this.forbiddenNow());
  protected readonly canResolve = computed(() => this.perms().includes('Discrepancy.Resolve') && !this.forbiddenNow());
  protected readonly filtered = computed(() => this.lane() !== 'tumu' || this.statuses().length > 0 || this.requestId() !== null || this.variantId() !== null);
  protected readonly pillLabel = computed(() => {
    const s = this.statuses();
    return s.length === 0 ? 'Durum' : `Durum: ${shipStatusView(s[0]).label}${s.length > 1 ? ` +${s.length - 1}` : ''}`;
  });

  async ngOnInit(): Promise<void> {
    const q = this.route.snapshot.queryParamMap;
    let bad = false;
    const talep = q.get('talep'), varyant = q.get('varyant'), sayfa = q.get('sayfa'), sirala = q.get('sirala');
    this.requestId.set(posInt(talep));
    this.variantId.set(posInt(varyant));
    if ((talep !== null && this.requestId() === null) || (varyant !== null && this.variantId() === null)) bad = true;
    if (sayfa !== null) { const p = posInt(sayfa); if (p === null) bad = true; else this.page.set(p); }
    if (sirala !== null) { if (SORT_VALUES.includes(sirala)) this.sort.set(sirala as ReplenishmentShipmentSort); else bad = true; }
    const durum = q.getAll('durum');
    if (durum.length > 0) {
      const sel = durum.filter((d) => d in SLUG).map((d) => SLUG[d]);
      if (sel.length !== durum.filter((d) => d !== 'tumu').length) bad = true;
      this.applyStatuses(sel);
    } else {
      await this.loadCounts();
      const c = this.counts();
      if (this.canResolve()) this.lane.set((c.fark ?? 0) > 0 ? 'fark' : 'yolda');
      else this.lane.set(this.canReceive() ? 'yolda' : 'tumu');
    }
    this.dropped.set(bad);
    await this.load();
    if (durum.length > 0) void this.loadCounts();
  }

  ngOnDestroy(): void {
    clearTimeout(this.flashTimer);
    clearTimeout(this.hlTimer);
  }

  private applyStatuses(sel: St[]): void {
    const only = sel.length === 1 ? sel[0] : null;
    this.lane.set(only === 'IN_TRANSIT' ? 'yolda' : only === 'DISCREPANCY' ? 'fark' : 'tumu');
    this.statuses.set(this.lane() === 'tumu' ? ALL.filter((x) => sel.includes(x)) : []);
  }

  private effective(): St[] {
    return this.lane() === 'yolda' ? ['IN_TRANSIT'] : this.lane() === 'fark' ? ['DISCREPANCY'] : this.statuses();
  }

  /** Lane counts are best effort: a failed count shows no badge, never an error. */
  protected async loadCounts(): Promise<void> {
    const one = async (s: St): Promise<number | null> => {
      try { return (await this.api.listReplenishmentShipments({ status: [s], pageSize: 1 })).totalCount; } catch { return null; }
    };
    const [yolda, fark] = await Promise.all([one('IN_TRANSIT'), one('DISCREPANCY')]);
    this.counts.set({ yolda, fark });
  }

  protected async load(): Promise<void> {
    const seq = ++this.seq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const s = this.effective();
      const r = await this.api.listReplenishmentShipments({
        page: this.page(), pageSize: SHIP_PAGE_SIZE, sort: this.sort(), status: s.length ? s : undefined,
        requestId: this.requestId() ?? undefined, variantId: this.variantId() ?? undefined,
      });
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

  private changed(): void {
    this.page.set(1);
    this.dropped.set(false);
    const p = new URLSearchParams();
    const d = this.lane() === 'yolda' ? ['yolda'] : this.lane() === 'fark' ? ['fark'] : this.statuses().length ? this.statuses().map((x) => Object.keys(SLUG).find((k) => SLUG[k] === x)!) : ['tumu'];
    for (const x of d) p.append('durum', x);
    p.set('sirala', this.sort());
    if (this.requestId() !== null) p.set('talep', String(this.requestId()));
    if (this.variantId() !== null) p.set('varyant', String(this.variantId()));
    this.location.replaceState(this.location.path().split('?')[0], p.toString());
    void this.load();
  }

  protected setLane(l: Lane): void {
    this.lane.set(l);
    this.statuses.set([]);
    this.changed();
  }

  protected onLaneKey(ev: KeyboardEvent): void {
    if (!['ArrowRight', 'ArrowLeft', 'ArrowUp', 'ArrowDown'].includes(ev.key)) return;
    ev.preventDefault();
    const order: Lane[] = ['yolda', 'fark', 'tumu'];
    const d = ev.key === 'ArrowRight' || ev.key === 'ArrowDown' ? 1 : -1;
    const next = order[(order.indexOf(this.lane()) + d + 3) % 3];
    this.setLane(next);
    setTimeout(() => document.getElementById('lane-' + next)?.focus());
  }

  protected isOn(s: St): boolean {
    return this.statuses().includes(s);
  }

  protected toggle(s: St): void {
    this.statuses.set(ALL.filter((x) => (x === s ? !this.isOn(s) : this.isOn(x))));
    this.changed();
  }

  protected clearStatuses(): void {
    this.statuses.set([]);
    this.changed();
  }

  protected clearAll(): void {
    this.lane.set('tumu');
    this.statuses.set([]);
    this.requestId.set(null);
    this.variantId.set(null);
    this.changed();
  }

  protected removeContext(kind: 'talep' | 'varyant'): void {
    (kind === 'talep' ? this.requestId : this.variantId).set(null);
    this.changed();
  }

  protected onSort(v: string): void {
    this.sort.set(v as ReplenishmentShipmentSort);
    this.changed();
  }

  protected goToPage(page: number): void {
    this.page.set(Math.min(Math.max(1, page), this.totalPages()));
    void this.load();
  }

  @HostListener('document:click', ['$event'])
  protected outside(ev: Event): void {
    if (this.popOpen() && ev.target instanceof Element && !ev.target.closest('.status-pop')) this.popOpen.set(false);
  }

  protected openDialog(s: ReplenishmentShipmentDetail, mode: ShipDialogMode): void {
    this.dlg.set({ s, mode });
  }

  protected async onFinished(out: ShipOutcome | null): Promise<void> {
    this.dlg.set(null);
    if (!out) return;
    if (out.forbidden) this.forbiddenNow.set(true);
    if (out.notice) this.flash(out.notice, out.persistent || out.problem);
    if (out.reload) {
      await Promise.all([this.load(), this.loadCounts()]);
      if (out.highlight) {
        this.highlight.set(out.highlight);
        clearTimeout(this.hlTimer);
        this.hlTimer = setTimeout(() => this.highlight.set(null), 1500);
      }
    }
  }

  private flash(n: Notice, persistent = false): void {
    this.flashMsg.set(n);
    clearTimeout(this.flashTimer);
    if (!persistent) this.flashTimer = setTimeout(() => this.flashMsg.set(null), 6000);
  }

  protected isShort(s: ReplenishmentShipmentDetail): boolean {
    return (toMillis(s.discrepancyQuantity ?? '') ?? 0n) > 0n;
  }
}
