import { Component, DestroyRef, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { IonContent, IonRefresher, IonRefresherContent } from '@ionic/angular';
import { ApiClient, LocationBalance, ProductVariantDetail, ReplenishmentRequestListItem, parseVariantId } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { compareQty, formatQty, formatTry, isZeroQty } from '../core/format';
import { RecentVariantsService } from '../core/recent-variants';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';

export type DetailState =
  | { kind: 'loading' }
  | { kind: 'found'; variant: ProductVariantDetail; openRequest: ReplenishmentRequestListItem | null; requestUnavailable: boolean }
  | { kind: 'invalid' }
  | { kind: 'notFound' }
  | { kind: 'error'; failure: FailureKind; message: string };

const OPEN_STATUSES = ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'] as const;
const STATUS_TEXT: Record<string, string> = {
  CREATED: 'Düzenlenebilir',
  PREPARING: 'Hazırlanıyor',
  ON_HOLD: 'Beklemede',
  PARTIALLY_SHIPPED: 'Kısmen gönderildi',
  SHIPPED: 'Yolda',
};

export interface Tile {
  label: string;
  empty: string;
  balance: LocationBalance;
  minimum: string | null;
  badge: string | null;
}

/** M04 (catalog part): product detail loaded by numeric VariantId from the route. */
@Component({
  selector: 'app-variant-detail',
  imports: [RouterLink, IonContent, IonRefresher, IonRefresherContent, IconComponent],
  templateUrl: './variant-detail.html',
  host: { class: 'pg' },
})
export class VariantDetailComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly recent = inject(RecentVariantsService);
  private variantId: number | null = null;
  private requestSeq = 0;

  protected readonly state = signal<DetailState>({ kind: 'loading' });
  protected readonly formatTry = formatTry;
  protected readonly formatQty = formatQty;
  protected readonly fetchedAt = signal<Date | null>(null);
  /** Set when a refresh failed but the previous data is still shown. */
  protected readonly refreshError = signal<string | null>(null);

  constructor() {
    inject(ActivatedRoute)
      .paramMap.pipe(takeUntilDestroyed(inject(DestroyRef)))
      .subscribe((params) => {
        this.variantId = parseVariantId(params.get('id') ?? '');
        void this.load();
      });
  }

  protected found(): (DetailState & { kind: 'found' }) | null {
    const s = this.state();
    return s.kind === 'found' ? s : null;
  }

  protected statusText(status: string): string {
    return STATUS_TEXT[status] ?? status;
  }

  protected hhmm(d: Date): string {
    return d.toLocaleTimeString('tr-TR', { hour: '2-digit', minute: '2-digit', hour12: false });
  }

  /** Shelf and warehouse tiles; the minimum comes from stockPolicy (null = line hidden). Zero beats below-minimum. */
  protected tiles(v: ProductVariantDetail): Tile[] {
    const tile = (label: string, empty: string, balance: LocationBalance, minimum: string | null): Tile => ({
      label,
      empty,
      balance,
      minimum,
      badge: isZeroQty(balance.onHand) ? empty : minimum !== null && (compareQty(balance.onHand, minimum) ?? 1) <= 0 ? 'Asgari altında' : null,
    });
    return [
      tile('Raf', 'Rafta yok', v.stock.shelf, v.stockPolicy.shelfMinimum),
      tile('Depo', 'Depoda yok', v.stock.warehouse, v.stockPolicy.warehouseMinimum),
    ];
  }

  protected showLedger(v: ProductVariantDetail): boolean {
    return !isZeroQty(v.stock.shelf.reserved) || !isZeroQty(v.stock.warehouse.reserved) || !isZeroQty(v.stock.inTransit.onHand);
  }

  protected inTransit(v: ProductVariantDetail): string | null {
    return isZeroQty(v.stock.inTransit.onHand) ? null : v.stock.inTransit.onHand;
  }

  protected async refresh(): Promise<void> {
    await this.load(true);
  }

  protected async pull(event: Event): Promise<void> {
    await this.load(true);
    (event.target as { complete?: () => void } | null)?.complete?.();
  }

  protected errorOf(): { failure: FailureKind; message: string } | null {
    const s = this.state();
    return s.kind === 'error' ? s : null;
  }

  /** Retry only for transient failures; 403 / 401 will not change by repeating. */
  protected canRetry(failure: FailureKind): boolean {
    return failure !== 'forbidden' && failure !== 'unauthenticated';
  }

  protected retry(): Promise<void> {
    return this.load();
  }

  private async load(silent = false): Promise<void> {
    // Bump first so a response still in flight for a previous id can never overwrite the invalid state.
    const seq = ++this.requestSeq;
    if (this.variantId === null) {
      this.state.set({ kind: 'invalid' });
      return;
    }
    const keep = silent && this.state().kind === 'found';
    if (!keep) {
      this.state.set({ kind: 'loading' });
    }
    this.refreshError.set(null);
    try {
      const variant = await this.api.getVariant(this.variantId);
      // The open request is secondary: if it fails, the stock block still shows and the row says so.
      let openRequest: ReplenishmentRequestListItem | null = null;
      let requestUnavailable = false;
      try {
        const page = await this.api.listReplenishmentRequests({ variantId: this.variantId, status: [...OPEN_STATUSES], pageSize: 1 });
        openRequest = page.items[0] ?? null;
      } catch {
        requestUnavailable = true;
      }
      if (seq === this.requestSeq) {
        this.state.set({ kind: 'found', variant, openRequest, requestUnavailable });
        this.fetchedAt.set(new Date());
        this.recent.add(variant.variantId);
      }
    } catch (e) {
      if (seq !== this.requestSeq) {
        return;
      }
      const failure = describeFailure(e);
      if (keep && failure.kind !== 'notFound' && failure.kind !== 'unauthenticated') {
        this.refreshError.set(failure.message);
        return;
      }
      if (failure.kind === 'notFound') {
        this.state.set({ kind: 'notFound' });
        return;
      }
      this.state.set({ kind: 'error', failure: failure.kind, message: failure.message });
      if (failure.kind === 'unauthenticated') {
        this.session.expire();
      }
    }
  }
}
