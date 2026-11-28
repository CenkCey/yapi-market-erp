import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, MOVEMENT_TYPES, StockMovement, parseVariantId } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import {
  LOCATION_OPTIONS, groupByDay, formatClock, locationChipClass, locationLabel,
  movementQuantity, movementTypeLabel, referenceLink, referenceText,
} from './movement-format';
import {
  MovementQueryState, isCanonicalMovement, parseMovementQuery, toMovementParams, toMovementsQuery,
} from './movement-query';

export type MovementListState = 'loading' | 'ready' | 'empty' | 'error';

@Component({
  selector: 'app-stock-movements',
  imports: [RouterLink],
  templateUrl: './movements.html',
})
export class StockMovementsComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly locationOptions = LOCATION_OPTIONS;
  protected readonly typeOptions = MOVEMENT_TYPES.map((value) => ({ value, label: movementTypeLabel(value) }));
  protected readonly locationLabel = locationLabel;
  protected readonly chipClass = locationChipClass;
  protected readonly typeLabel = movementTypeLabel;
  protected readonly clock = formatClock;
  protected readonly quantity = movementQuantity;
  protected readonly refLink = referenceLink;
  protected readonly refText = referenceText;
  protected readonly skeletonRows = [1, 2, 3, 4, 5, 6];

  protected readonly state = signal<MovementListState>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<StockMovement[]>([]);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loadingMore = signal(false);
  protected readonly moreFailure = signal<Failure | null>(null);
  protected readonly announce = signal('');
  protected readonly restarted = signal(false);
  protected readonly filter = signal<MovementQueryState>({ variantId: undefined, location: undefined, movementType: undefined });
  protected readonly variantInput = signal('');
  protected readonly variantInvalid = signal(false);

  protected readonly groups = computed(() => groupByDay(this.items()));
  protected readonly hasFilters = computed(() => {
    const f = this.filter();
    return f.variantId !== undefined || !!f.location || !!f.movementType;
  });
  protected readonly quantityHeader = computed(() => {
    const l = this.filter().location;
    return l ? `Miktar (${locationLabel(l)} açısından)` : 'Miktar';
  });

  private appliedKey: string | null = null;
  private loadSeq = 0;

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => this.loadSeq++);
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const next = parseMovementQuery(map);
      if (!isCanonicalMovement(map, next)) {
        void this.router.navigate([], { relativeTo: this.route, queryParams: toMovementParams(next), replaceUrl: true });
      }
      const key = JSON.stringify(next);
      if (key === this.appliedKey) return;
      this.appliedKey = key;
      this.filter.set(next);
      this.variantInput.set(next.variantId === undefined ? '' : String(next.variantId));
      this.variantInvalid.set(false);
      this.restarted.set(false);
      void this.load();
    });
  }

  protected async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.loadingMore.set(false);
    this.moreFailure.set(null);
    this.state.set('loading');
    this.failure.set(null);
    try {
      const result = await this.api.getStockMovements(toMovementsQuery(this.filter()));
      if (seq !== this.loadSeq) return;
      this.items.set(result.items);
      this.nextCursor.set(result.nextCursor);
      this.state.set(result.items.length === 0 ? 'empty' : 'ready');
    } catch (error) {
      if (seq !== this.loadSeq) return;
      this.failure.set(describeFailure(error));
      this.state.set('error');
    }
  }

  protected async loadMore(): Promise<void> {
    const cursor = this.nextCursor();
    if (cursor === null || this.loadingMore()) return;
    const seq = this.loadSeq;
    this.loadingMore.set(true);
    this.moreFailure.set(null);
    try {
      const result = await this.api.getStockMovements(toMovementsQuery(this.filter(), cursor));
      if (seq !== this.loadSeq) return;
      this.items.update((all) => [...all, ...result.items]);
      this.nextCursor.set(result.nextCursor);
      this.announce.set(`${result.items.length} hareket daha yüklendi`);
      this.loadingMore.set(false);
    } catch (error) {
      if (seq !== this.loadSeq) return;
      const failure = describeFailure(error);
      this.loadingMore.set(false);
      if (failure.fieldErrors['cursor']) {
        // Stale or rotated cursor: restart silently from the first page, with a note.
        await this.load();
        if (this.state() !== 'error') this.restarted.set(true);
        return;
      }
      this.moreFailure.set(failure);
    }
  }

  private navigateTo(next: MovementQueryState): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: toMovementParams(next) });
  }

  protected onLocation(value: string): void {
    this.navigateTo({ ...this.filter(), location: (value || undefined) as MovementQueryState['location'] });
  }

  protected onType(value: string): void {
    this.navigateTo({ ...this.filter(), movementType: (value || undefined) as MovementQueryState['movementType'] });
  }

  /** Applied on Enter or blur, and at once when the box is emptied; digits only, invalid text is not sent. */
  protected applyVariant(raw: string): void {
    const text = raw.trim();
    this.variantInput.set(text);
    if (text === '') {
      this.variantInvalid.set(false);
      if (this.filter().variantId !== undefined) this.navigateTo({ ...this.filter(), variantId: undefined });
      return;
    }
    const id = parseVariantId(text);
    this.variantInvalid.set(id === null);
    if (id !== null && id !== this.filter().variantId) this.navigateTo({ ...this.filter(), variantId: id });
  }

  protected resetFilters(): void {
    this.navigateTo({ variantId: undefined, location: undefined, movementType: undefined });
  }
}
