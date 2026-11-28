import { Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { IonContent, IonRefresher, IonRefresherContent } from '@ionic/angular';
import { ApiClient, DashboardSummary, DashboardUrgentItem } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { SessionService } from '../core/session.service';
import { NavBadgesService } from '../shell/nav-badges';
import { PendingReceive, PendingReceiveStore } from '../receive/pending-receive';
import { relativeSince } from '../core/format';
import { IconComponent, IconName } from '../shared/icon';
import { ThemePickerComponent } from '../shared/theme-picker';

export const STALE_AFTER_MS = 10 * 60 * 1000;
const COLLAPSED_ROWS = 5;
/** Kinds whose work happens on the web only (spec M02 deep-link table). */
const WEB_ONLY = new Set([
  'REPLENISHMENT_TO_PREPARE',
  'REPLENISHMENT_DISCREPANCY',
  'STOCK_COUNT_APPROVAL',
  'PROCUREMENT_APPROVAL',
  'RECEIPT_OVERDUE',
  'RECEIPT_EXPECTED',
]);

export interface UrgentTarget {
  link: ['/urun', number] | ['/teslim-al', number] | ['/teslim-al'] | null;
  webTag: boolean;
}

/**
 * Deep link per urgent kind. The product is the only mobile screen that exists for these kinds today; a kind without a
 * known variant is a plain row. REPLENISHMENT_TO_RECEIVE opens /teslim-al/:targetId (shipment id), fallback /teslim-al.
 * Unknown kinds never link (never invent urgency).
 */
export function urgentTarget(item: Pick<DashboardUrgentItem, 'kind' | 'variantId'> & { targetId?: number }, canReceive = true): UrgentTarget {
  if (item.kind === 'REPLENISHMENT_TO_RECEIVE') {
    // Without Replenishment.Receive the route guard would bounce the tap back to Home, so show the row as information only.
    if (!canReceive) return { link: null, webTag: false };
    return { link: Number.isSafeInteger(item.targetId) && item.targetId! > 0 ? ['/teslim-al', item.targetId!] : ['/teslim-al'], webTag: false };
  }
  return { link: WEB_ONLY.has(item.kind) && item.variantId !== null ? ['/urun', item.variantId] : null, webTag: WEB_ONLY.has(item.kind) };
}

export interface Tile {
  label: string;
  value: string;
  warn: boolean;
  /** List behind the count; "Kritik raf" stays information only (ADR-053, no mobile list of critical SKUs). */
  link?: string;
}

/** Icon and Turkish verb per urgent kind (design section 10); unknown kinds get a neutral info row. */
const KIND: Record<string, [IconName, string]> = {
  REPLENISHMENT_TO_RECEIVE: ['truck', 'Teslim al'],
  REPLENISHMENT_TO_PREPARE: ['list', 'Hazırlanacak'],
  REPLENISHMENT_DISCREPANCY: ['warn', 'Teslim farkı'],
  STOCK_COUNT_APPROVAL: ['clip', 'Sayım onayı'],
  PROCUREMENT_APPROVAL: ['check', 'Satın alma onayı'],
  RECEIPT_OVERDUE: ['clock', 'Geciken mal kabul'],
  RECEIPT_EXPECTED: ['truck', 'Beklenen mal kabul'],
};
export const urgentKind = (kind: string): [IconName, string] => KIND[kind] ?? ['info', 'İş'];

/** Tiles by permission (spec M02): shelf staff and manager, warehouse, purchasing. Counts; only shelf list counts link. */
export function tilesFor(permissions: readonly string[], s: DashboardSummary, pendingDeliveries: number | null): Tile[] {
  const has = (p: string) => permissions.includes(p);
  if (has('Replenishment.Edit')) {
    return [
      { label: 'Kritik raf ürünü', value: String(s.criticalShelfSkus), warn: s.criticalShelfSkus > 0 },
      { label: 'Açık talep', value: String(s.openReplenishmentRequests), warn: false, link: '/talepler' },
      { label: 'Bekleyen teslimat', value: pendingDeliveries === null ? '—' : String(pendingDeliveries), warn: false, link: '/teslim-al' },
    ];
  }
  if (has('Replenishment.Fulfil')) {
    return [
      { label: 'Kritik depo ürünü', value: String(s.criticalWarehouseSkus), warn: s.criticalWarehouseSkus > 0 },
      { label: 'Beklenen mal kabul', value: String(s.expectedReceipts), warn: false },
    ];
  }
  if (has('Procurement.Approve')) {
    return [
      { label: 'Kritik depo ürünü', value: String(s.criticalWarehouseSkus), warn: s.criticalWarehouseSkus > 0 },
      { label: 'Satın alma talebi', value: String(s.pendingProcurementRequests), warn: false },
      { label: 'Açık sipariş', value: String(s.openPurchaseOrders), warn: false },
    ];
  }
  return [];
}

export { relativeSince } from '../core/format';

type HomeState =
  | { kind: 'loading' }
  | { kind: 'ready'; summary: DashboardSummary; pendingDeliveries: number | null }
  | { kind: 'error'; failure: FailureKind; message: string };

/** M02 home: status tiles, server-ranked urgent list and the dominant lookup action. Never shows sales or movements. */
@Component({
  selector: 'app-home',
  imports: [RouterLink, IonContent, IonRefresher, IonRefresherContent, IconComponent, ThemePickerComponent],
  host: { class: 'pg' },
  templateUrl: './home.html',
})
export class HomeComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly badges = inject(NavBadgesService);
  private seq = 0;
  private readonly pendingStore = inject(PendingReceiveStore);
  /** Own unknown-outcome receives (ADR-052 S6): shown even when the dashboard fails. */
  protected readonly pendingReceives = signal<PendingReceive[]>([]);

  protected readonly state = signal<HomeState>({ kind: 'loading' });
  protected readonly fetchedAt = signal<Date | null>(null);
  protected readonly now = signal(Date.now());
  protected readonly refreshError = signal<string | null>(null);
  protected readonly showAll = signal(false);
  protected readonly stale = computed(() => {
    const at = this.fetchedAt();
    return at !== null && this.now() - at.getTime() > STALE_AFTER_MS;
  });
  protected target(u: DashboardUrgentItem): UrgentTarget {
    return urgentTarget(u, this.session.currentUser()?.permissions.includes('Replenishment.Receive') ?? false);
  }
  protected readonly since = relativeSince;
  protected readonly kind = urgentKind;
  protected readonly menuOpen = signal(false);
  protected readonly canSupport = computed(() => !!this.session.currentUser()?.permissions.includes('Support.Submit'));
  protected readonly user = this.session.currentUser;
  protected readonly initials = computed(() =>
    (this.user()?.displayName ?? '').split(/\s+/).filter(Boolean).slice(0, 2).map((w) => w[0].toLocaleUpperCase('tr-TR')).join('') || '?',
  );

  constructor() {
    const timer = setInterval(() => this.now.set(Date.now()), 30_000);
    inject(DestroyRef).onDestroy(() => clearInterval(timer));
    this.refreshPending();
    void this.load();
  }

  /** Ionic calls this each time the page becomes active again (the component is cached, not recreated). */
  ionViewWillEnter(): void {
    this.refreshPending();
  }

  private refreshPending(): void {
    void this.pendingStore.forUser(this.session.currentUser()?.userId).then((l) => this.pendingReceives.set(l), () => undefined);
  }

  protected ready(): (HomeState & { kind: 'ready' }) | null {
    const s = this.state();
    return s.kind === 'ready' ? s : null;
  }

  protected errorOf(): (HomeState & { kind: 'error' }) | null {
    const s = this.state();
    return s.kind === 'error' ? s : null;
  }

  protected tiles(r: HomeState & { kind: 'ready' }): Tile[] {
    return tilesFor(this.session.currentUser()?.permissions ?? [], r.summary, r.pendingDeliveries);
  }

  protected rows(items: DashboardUrgentItem[]): DashboardUrgentItem[] {
    return this.showAll() ? items : items.slice(0, COLLAPSED_ROWS);
  }

  /** storeDate "2026-11-25" -> "25 Kasım" (noon avoids a day shift at any offset). */
  protected storeDay(date: string): string {
    const d = new Date(date + 'T12:00:00');
    return isNaN(d.getTime()) ? date : d.toLocaleDateString('tr-TR', { day: 'numeric', month: 'long' });
  }

  /** Same product name on two urgent rows: the SKU tail ("15L") tells them apart (the contract has no variant text). */
  protected isDup(label: string | null): boolean {
    const items = this.ready()?.summary.urgent.items ?? [];
    return !!label && items.filter((i) => i.label === label).length > 1;
  }

  protected skuTail(sku: string): string {
    return sku.split('-').pop() || sku;
  }

  protected hhmm(d: Date): string {
    return d.toLocaleTimeString('tr-TR', { hour: '2-digit', minute: '2-digit', hour12: false });
  }

  protected canRetry(failure: FailureKind): boolean {
    return failure !== 'forbidden' && failure !== 'unauthenticated';
  }

  protected retry(): Promise<void> {
    return this.load();
  }

  protected refresh(): Promise<void> {
    return this.load(true);
  }

  protected async pull(event: Event): Promise<void> {
    await this.load(true);
    (event.target as { complete?: () => void } | null)?.complete?.();
  }

  protected logout(): Promise<void> {
    return this.session.logout();
  }

  private async load(silent = false): Promise<void> {
    const seq = ++this.seq;
    const keep = silent && this.state().kind === 'ready';
    if (!keep) this.state.set({ kind: 'loading' });
    this.refreshError.set(null);
    try {
      const wantsShipments = (this.session.currentUser()?.permissions ?? []).includes('Replenishment.Edit');
      const [summary, pendingDeliveries] = await Promise.all([
        this.api.getDashboardSummary(),
        // Secondary: its failure shows "—" in the tile, never blocks the home.
        wantsShipments
          ? this.api.listReplenishmentShipments({ status: 'IN_TRANSIT', pageSize: 1 }).then(
              (p) => p.totalCount,
              () => null,
            )
          : Promise.resolve(null),
      ]);
      if (seq !== this.seq) return;
      this.state.set({ kind: 'ready', summary, pendingDeliveries });
      this.badges.openRequests.set(summary.openReplenishmentRequests);
      if (wantsShipments) this.badges.inTransit.set(pendingDeliveries);
      this.fetchedAt.set(new Date());
      this.now.set(Date.now());
    } catch (e) {
      if (seq !== this.seq) return;
      const failure = describeFailure(e);
      if (keep && failure.kind !== 'forbidden' && failure.kind !== 'unauthenticated') {
        this.refreshError.set(failure.message);
        return;
      }
      this.state.set({ kind: 'error', failure: failure.kind, message: failure.message });
      if (failure.kind === 'unauthenticated') this.session.expire();
    }
  }
}
