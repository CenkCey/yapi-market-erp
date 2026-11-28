import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiClient, ProductVariantDetail, StockMovement, parseVariantId } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatTry } from '../core/format';
import { SessionService } from '../core/session.service';
import { formatQuantity, isZeroQuantity, locationShare } from '../core/quantity';
import { formatClock, locationChipClass, locationLabel, referenceLink, referenceText } from '../stock/movement-format';
import { SupplierMappingCardComponent } from '../suppliers/supplier-mapping-card';
import { ProductListContext } from './list-query';

@Component({
  selector: 'app-product-detail',
  imports: [RouterLink, SupplierMappingCardComponent],
  templateUrl: './product-detail.html',
})
export class ProductDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly canOpening = computed(() => !!this.session.currentUser()?.permissions.includes('OpeningBalance.Post'));
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly formatTry = formatTry;
  protected readonly formatQuantity = formatQuantity;
  protected readonly isZero = isZeroQuantity;
  protected readonly clock = formatClock;
  protected readonly chipClass = locationChipClass;
  protected readonly locationLabel = locationLabel;
  protected readonly refLink = referenceLink;
  protected readonly refText = referenceText;
  protected readonly recentState = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly recent = signal<StockMovement[]>([]);
  protected readonly share = computed(() => {
    const s = this.variant()?.stock;
    return s ? locationShare(s.shelf.onHand, s.warehouse.onHand, s.inTransit.onHand, s.total) : null;
  });
  protected readonly state = signal<'loading' | 'ready' | 'invalid' | 'error'>('loading');
  protected readonly variant = signal<ProductVariantDetail | null>(null);
  protected readonly failure = signal<Failure | null>(null);
  protected readonly listQuery = inject(ProductListContext).params;
  private readonly suppliersCard = viewChild(SupplierMappingCardComponent);
  private currentId: number | null = null;

  hasUnsaved(): boolean {
    return !!this.suppliersCard()?.hasUnsaved();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((params) => {
      this.currentId = parseVariantId(params.get('variantId') ?? '');
      void this.load();
    });
  }

  protected async load(): Promise<void> {
    if (this.currentId === null) {
      this.state.set('invalid');
      return;
    }
    const requested = this.currentId;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const result = await this.api.getVariant(requested);
      if (requested !== this.currentId) {
        return;
      }
      this.variant.set(result);
      this.state.set('ready');
      void this.loadRecent(requested);
    } catch (error) {
      if (requested !== this.currentId) {
        return;
      }
      this.failure.set(describeFailure(error));
      this.state.set('error');
    }
  }

  /** The stock tiles stay visible when this fails. */
  protected async loadRecent(id: number = this.currentId ?? 0): Promise<void> {
    this.recentState.set('loading');
    try {
      const result = await this.api.getStockMovements({ variantId: id, pageSize: 5 });
      if (id !== this.currentId) return;
      this.recent.set(result.items);
      this.recentState.set('ready');
    } catch {
      if (id === this.currentId) this.recentState.set('error');
    }
  }
}
