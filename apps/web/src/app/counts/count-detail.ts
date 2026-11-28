import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiClient, ApiError, StockCount, newIdempotencyKey } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { COUNT_LOCATION_LABEL, COUNT_REASON_LABEL, CountStatusBadgeComponent, countSummary, diffView, statusLabel } from './count-common';

export type DecisionKind = 'approve' | 'reject' | 'cancel';
interface Notice { cls: 'alert-error' | 'alert-warn' | 'alert-info'; text: string; detail?: string }

@Component({ selector: 'app-count-detail', imports: [RouterLink, CountStatusBadgeComponent, ModalDirective], templateUrl: './count-detail.html' })
export class StockCountDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly session = inject(SessionService);
  private etag = '';
  private key: string | null = null;

  protected readonly formatDateTime = formatDateTime;
  protected readonly formatQuantity = formatQuantity;
  protected readonly diffView = diffView;
  protected readonly locationLabel = COUNT_LOCATION_LABEL;
  protected readonly reasonLabel = COUNT_REASON_LABEL;
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly count = signal<StockCount | null>(null);
  protected readonly justCreated = signal(false);
  protected readonly onlyDiff = signal(false);
  protected readonly dialog = signal<DecisionKind | null>(null);
  protected readonly busy = signal(false);
  protected readonly dialogError = signal<string | null>(null);
  protected readonly notice = signal<Notice | null>(null);
  protected readonly fourEyes = signal(false);

  private readonly perms = computed(() => this.session.currentUser()?.permissions ?? []);
  protected readonly isApprover = computed(() => this.perms().includes('Stock.Adjust.Approve'));
  /** UX hint only: the API enforces ownership and the four-eyes rule. */
  protected readonly isOwner = computed(() => {
    const me = this.session.currentUser()?.userId;
    return !!me && me === this.count()?.createdBy.userId;
  });
  protected readonly isSubmitted = computed(() => this.count()?.status === 'SUBMITTED');
  protected readonly canDecide = computed(() => this.isSubmitted() && this.isApprover() && !this.isOwner() && !this.fourEyes());
  protected readonly canCancel = computed(() => this.isSubmitted() && this.isOwner());
  protected readonly summary = computed(() => countSummary(this.count()?.lines ?? []));
  protected readonly shown = computed(() => {
    const lines = this.count()?.lines ?? [];
    return this.onlyDiff() ? lines.filter((l) => diffView(l.countedQuantity, l.systemQuantity).dir !== 'eq') : lines;
  });
  protected readonly statusText = computed(() => statusLabel(this.count()?.status ?? ''));

  ngOnInit(): void {
    this.justCreated.set(this.route.snapshot.queryParamMap.get('yeni') === '1');
    void this.load();
  }

  protected id(): number {
    return Number(this.route.snapshot.paramMap.get('stockCountId'));
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.failure.set(null);
    await this.fetch();
  }

  private async fetch(): Promise<boolean> {
    try {
      const r = await this.api.getStockCount(this.id());
      this.count.set(r.value);
      this.etag = r.etag;
      this.state.set('ready');
      return true;
    } catch (e) {
      this.failure.set(describeFailure(e));
      this.state.set('error');
      return false;
    }
  }

  protected open(kind: DecisionKind): void {
    this.dialogError.set(null);
    this.key = null;
    this.dialog.set(kind);
  }

  protected async confirm(): Promise<void> {
    const kind = this.dialog();
    if (!kind || this.busy()) return;
    this.busy.set(true);
    this.dialogError.set(null);
    this.key ??= newIdempotencyKey(); // reused for retries of the same approve attempt
    try {
      const id = this.id();
      const r = kind === 'approve' ? await this.api.approveStockCount(id, this.etag, this.key) : kind === 'reject' ? await this.api.rejectStockCount(id, this.etag) : await this.api.cancelStockCount(id, this.etag);
      this.count.set(r.value);
      this.etag = r.etag;
      this.notice.set(null);
      this.justCreated.set(false);
      this.dialog.set(null);
      setTimeout(() => document.getElementById('c-banner')?.focus());
    } catch (e) {
      await this.explain(e);
    } finally {
      this.busy.set(false);
    }
  }

  private async explain(e: unknown): Promise<void> {
    const code = e instanceof ApiError ? e.code : undefined;
    const status = e instanceof ApiError ? e.status : 0;
    if (code === 'STALE_VERSION' || status === 412 || status === 428) {
      this.dialog.set(null);
      await this.fetch();
      this.notice.set({ cls: 'alert-warn', text: 'Sayım siz işlem yaparken değişti. Güncel hali yüklendi; kontrol edip tekrar deneyin.' });
    } else if (code === 'INVALID_STATE_TRANSITION') {
      this.dialog.set(null);
      await this.fetch();
      this.notice.set({ cls: 'alert-info', text: `Bu sayım zaten sonuçlanmış: ${this.statusText()}.` });
    } else if (code === 'INSUFFICIENT_STOCK') {
      this.dialog.set(null);
      this.notice.set({
        cls: 'alert-error',
        text: 'Onaylanamadı: bir eksik fark, kullanılabilir stoğu (rezervler dahil) eksiye düşürürdü. Sayım hâlâ onay bekliyor; hiçbir stok değişmedi.',
        detail: e instanceof ApiError ? e.problem?.detail : undefined,
      });
    } else if (code === 'FOUR_EYES_REQUIRED') {
      this.dialog.set(null);
      this.fourEyes.set(true);
      this.notice.set({ cls: 'alert-warn', text: 'Kendi sayımınızı onaylayamaz veya reddedemezsiniz (dört göz kuralı).' });
    } else if (code === 'FORBIDDEN' || status === 403) {
      this.dialog.set(null);
      this.notice.set({ cls: 'alert-error', text: 'Bu işlem için yetkiniz yok.' });
    } else if (code === 'VALIDATION_FAILED') {
      this.dialog.set(null);
      this.notice.set({ cls: 'alert-error', text: 'Fazla miktar stok üst sınırını aşıyor; onaylanamadı.' });
    } else if (status === 503 || (e instanceof ApiError === false && describeFailure(e).kind === 'network')) {
      this.dialogError.set('Sistem meşgul, tekrar deneyin.'); // dialog stays, same key
    } else {
      this.dialogError.set(describeFailure(e).message);
    }
  }
}
