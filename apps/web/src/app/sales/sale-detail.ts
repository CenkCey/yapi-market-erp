import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiClient, ApiError, Sale, newIdempotencyKey } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime, formatTry } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { SaleStatusBadgeComponent } from './sale-status-badge';
import { centsToMoney, estimatedTotal, lineCents } from './sales-basket';

export const MAX_REASON = 500;

@Component({
  selector: 'app-sale-detail',
  imports: [RouterLink, SaleStatusBadgeComponent, ModalDirective],
  templateUrl: './sale-detail.html',
})
export class SaleDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly session = inject(SessionService);
  private etag = '';
  private key: string | null = null;

  protected readonly formatDateTime = formatDateTime;
  protected readonly formatTry = formatTry;
  protected readonly formatQuantity = formatQuantity;
  protected readonly maxReason = MAX_REASON;
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly sale = signal<Sale | null>(null);
  protected readonly justCreated = signal(false);
  protected readonly dialogOpen = signal(false);
  protected readonly reason = signal('');
  protected readonly busy = signal(false);
  protected readonly dialogError = signal<string | null>(null);

  /** UI hint only; the backend authorises the cancel. */
  protected readonly canCancel = computed(() => !!this.session.currentUser()?.permissions.includes('Sales.Cancel') && this.sale()?.status === 'COMPLETED');
  protected readonly total = computed(() => formatTry(estimatedTotal((this.sale()?.lines ?? []).map((l) => ({ unitPrice: l.unitPrice, quantity: l.quantity })))));
  protected readonly reasonValid = computed(() => this.reason().trim().length > 0 && this.reason().length <= MAX_REASON);

  ngOnInit(): void {
    this.justCreated.set(this.route.snapshot.queryParamMap.get('yeni') === '1');
    void this.load();
  }

  protected id(): number {
    return Number(this.route.snapshot.paramMap.get('saleId'));
  }

  protected lineTotal(price: string, qty: string): string {
    return formatTry(centsToMoney(lineCents(price, qty) ?? 0n));
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.failure.set(null);
    try {
      const r = await this.api.getSale(this.id());
      this.sale.set(r.value);
      this.etag = r.etag;
      this.state.set('ready');
    } catch (e) {
      this.failure.set(describeFailure(e));
      this.state.set('error');
    }
  }

  protected openDialog(): void {
    this.reason.set('');
    this.dialogError.set(null);
    this.key = null;
    this.dialogOpen.set(true);
  }

  protected onReason(text: string): void {
    this.reason.set(text);
    this.key = null; // edited reason = new attempt
  }

  protected async confirmCancel(): Promise<void> {
    if (this.busy() || !this.reasonValid()) return;
    this.busy.set(true);
    this.dialogError.set(null);
    this.key ??= newIdempotencyKey();
    try {
      const r = await this.api.cancelSale(this.id(), this.reason().trim(), this.etag, this.key);
      this.sale.set(r.value);
      this.etag = r.etag;
      this.justCreated.set(false);
      this.dialogOpen.set(false);
    } catch (e) {
      if (e instanceof ApiError && (e.code === 'STALE_VERSION' || e.status === 412)) {
        this.dialogError.set('Kayıt değişti, yenileyin.');
        await this.load();
      } else if (e instanceof ApiError && e.code === 'INVALID_STATE_TRANSITION') {
        this.dialogOpen.set(false);
        await this.load(); // already cancelled elsewhere
      } else {
        this.dialogError.set(describeFailure(e).message);
      }
    } finally {
      this.busy.set(false);
    }
  }
}
