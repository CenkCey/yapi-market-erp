import { Component, DestroyRef, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { IonContent, IonRefresher, IonRefresherContent } from '@ionic/angular';
import { ApiClient, ApiError, NetworkError, ReplenishmentRequest } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { compareQty, formatQty } from '../core/format';
import { SessionService } from '../core/session.service';
import { ConnectivityService } from '../core/connectivity';
import { IconComponent } from '../shared/icon';
import { KeypadComponent } from '../shared/keypad';
import { deltaText, parseQuantityInput, statusText, statusTone, toInput } from './status';

interface Notice { cls: 'banner-warn' | 'banner-info' | 'banner-error'; text: string }

/** M05 detail: edit quantity only while CREATED (server enforces), cancel with reason. ETag from the last GET goes in If-Match. */
@Component({
  selector: 'app-request-detail',
  imports: [RouterLink, IonContent, IonRefresher, IonRefresherContent, IconComponent, KeypadComponent],
  templateUrl: './request-detail.html',
  host: { class: 'pg kpg', '[class.wide]': 'cancelOpen()' },
})
export class RequestDetailComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  /** Write actions are disabled while the server is unreachable (product decision 2026-11-28). */
  protected readonly offline = inject(ConnectivityService).offline;
  private id = 0;
  private etag = '';
  private readonly router = inject(Router);
  /** Canonical quantity of the write in flight (null for cancel), for reconciling after an unknown outcome. */
  private pending: string | null = null;
  private dirty = false;

  protected readonly req = signal<ReplenishmentRequest | null>(null);
  protected readonly loading = signal(true);
  protected readonly loadError = signal<{ kind: FailureKind; message: string } | null>(null);
  protected readonly notFound = signal(false);
  protected readonly draft = signal('');
  protected readonly qtyError = signal<string | null>(null);
  protected readonly reasonError = signal<string | null>(null);
  protected readonly notice = signal<Notice | null>(null);
  protected readonly busy = signal(false);
  /** Set by REQUEST_LOCKED / 403 so the screen stays read-only even if the reload fails. */
  protected readonly readOnly = signal(false);
  protected readonly cancelOpen = signal(false);
  protected readonly reason = signal('');
  protected readonly formatQty = formatQty;
  protected readonly statusText = statusText;
  protected readonly statusTone = statusTone;

  constructor() {
    inject(ActivatedRoute)
      .paramMap.pipe(takeUntilDestroyed(inject(DestroyRef)))
      .subscribe((p) => {
        this.id = Number(p.get('id'));
        void this.load();
      });
  }

  protected canWrite(): boolean {
    return !!this.session.currentUser()?.permissions.includes('Replenishment.Edit');
  }

  protected editable(): boolean {
    return this.req()?.status === 'CREATED' && this.canWrite() && !this.readOnly();
  }

  protected locked(): boolean {
    const r = this.req();
    return !!r && !this.editable();
  }

  /** Typed (hardware keyboard) or keypad text; marks the draft dirty so a reload never overwrites it. */
  protected setDraft(value: string): void {
    this.draft.set(value);
    this.dirty = true;
    this.qtyError.set(null);
  }

  protected async pull(event: Event): Promise<void> {
    await this.load();
    (event.target as { complete?: () => void } | null)?.complete?.();
  }

  /** An untouched draft follows the server value; a typed (dirty) one is never overwritten. */
  protected async load(): Promise<boolean> {
    this.loadError.set(null);
    if (!this.req()) this.loading.set(true);
    try {
      const { value, etag } = await this.api.getReplenishmentRequest(this.id);
      this.req.set(value);
      this.etag = etag;
      if (!this.dirty) this.draft.set(toInput(value.quantity));
      this.notFound.set(false);
      return true;
    } catch (e) {
      const f = describeFailure(e);
      if (f.kind === 'notFound') this.gone();
      else {
        if (f.kind === 'forbidden') this.readOnly.set(true);
        this.loadError.set({ kind: f.kind, message: f.message });
      }
      if (f.kind === 'unauthenticated') this.session.expire();
      return false;
    } finally {
      this.loading.set(false);
    }
  }

  protected canRetry(kind: FailureKind): boolean {
    return kind !== 'forbidden' && kind !== 'unauthenticated';
  }

  protected delta(): string | null {
    const r = this.req();
    const q = parseQuantityInput(this.draft());
    return r && q ? deltaText(q, r.quantity) : null;
  }

  private gone(): void {
    this.notFound.set(true);
    void this.router.navigate(['/talepler'], { state: { notice: 'Talep bulunamadı.' } });
  }

  protected async save(): Promise<void> {
    const r = this.req();
    if (!r || this.busy() || this.offline() || !this.editable()) return;
    const q = parseQuantityInput(this.draft());
    if (q === null) return void this.qtyError.set('Sıfırdan büyük bir miktar yazın. Ondalık için virgül kullanın, binlik ayracı yazmayın.');
    if (!r.unit.allowsFractionalQuantity && !q.endsWith('.000')) return void this.qtyError.set('Bu birimde ondalık miktar girilemez.');
    if (compareQty(q, r.quantity) === 0) return void this.notice.set({ cls: 'banner-info', text: 'Miktar değişmedi; kaydedilecek bir şey yok.' }); // no call
    this.pending = q;
    await this.write(() => this.api.changeReplenishmentQuantity(this.id, q, this.etag), 'Miktar güncellendi.');
  }

  protected async confirmCancel(): Promise<void> {
    const reason = this.reason().trim();
    if (!this.req() || this.busy() || this.offline() || !this.editable()) return;
    if (reason.length < 1 || reason.length > 500) return void this.reasonError.set('İptal nedeni 1-500 karakter olmalı.');
    this.pending = null;
    await this.write(() => this.api.cancelReplenishmentRequest(this.id, reason, this.etag), 'Talep iptal edildi.');
  }

  private async write(call: () => Promise<{ value: ReplenishmentRequest; etag: string }>, done: string): Promise<void> {
    this.busy.set(true); // synchronous guard against double taps
    this.notice.set(null);
    this.qtyError.set(null);
    this.reasonError.set(null);
    try {
      const { value, etag } = await call();
      this.req.set(value);
      this.etag = etag;
      this.dirty = false;
      this.draft.set(toInput(value.quantity));
      this.cancelOpen.set(false);
      this.notice.set({ cls: 'banner-info', text: done });
    } catch (e) {
      await this.explain(e);
    } finally {
      this.busy.set(false);
    }
  }

  /** After a reload following STALE_VERSION or a lost response: say what actually happened instead of guessing. */
  private async reconcile(fallback: Notice): Promise<void> {
    await this.load();
    const r = this.req();
    if (!r) return void this.notice.set(fallback);
    if (this.pending !== null && compareQty(r.quantity, this.pending) === 0) {
      this.dirty = false;
      this.draft.set(toInput(r.quantity));
      this.notice.set({ cls: 'banner-info', text: 'Miktar kaydedildi.' });
    } else if (this.pending === null && r.status === 'CANCELLED') {
      this.notice.set({ cls: 'banner-info', text: 'Talep iptal edildi.' });
    } else if (r.status !== 'CREATED') {
      this.readOnly.set(r.status === 'PREPARING' ? true : this.readOnly());
      this.notice.set({ cls: 'banner-info', text: `Talebin durumu değişti: ${statusText(r.status)}. Miktar artık değiştirilemez.` });
    } else {
      this.notice.set(fallback);
    }
  }

  private async explain(e: unknown): Promise<void> {
    const code = e instanceof ApiError ? e.code : undefined;
    const status = e instanceof ApiError ? e.status : 0;
    if (code === 'STALE_VERSION' || status === 412 || status === 428) {
      await this.reconcile({ cls: 'banner-warn', text: 'Talep başka bir cihazda değişti. Güncel hali yüklendi; yazdığınız değer korundu, kontrol edip tekrar kaydedin.' });
    } else if (code === 'REQUEST_LOCKED') {
      this.readOnly.set(true);
      this.cancelOpen.set(false);
      await this.load();
      this.notice.set({ cls: 'banner-info', text: 'Depo hazırlığı başladı; talep artık değiştirilemez.' });
    } else if (code === 'INVALID_STATE_TRANSITION') {
      this.cancelOpen.set(false);
      await this.load();
      this.notice.set({ cls: 'banner-info', text: `Talebin durumu değişti${this.req() ? ': ' + statusText(this.req()!.status) : ''}. Güncel hali gösteriliyor.` });
    } else if (code === 'FRACTION_NOT_ALLOWED') {
      this.qtyError.set('Bu birimde ondalık miktar girilemez.');
    } else if (code === 'VALIDATION_FAILED') {
      if (this.cancelOpen()) this.reasonError.set('İptal nedenini kontrol edin (1-500 karakter).');
      else this.qtyError.set('Geçerli bir miktar yazın.');
    } else if (e instanceof NetworkError) {
      await this.reconcile({ cls: 'banner-warn', text: 'Bağlantı koptu: işlemin sonucu bilinmiyor. Güncel hali yüklendi; kontrol edip gerekirse tekrar deneyin.' });
    } else {
      const f = describeFailure(e);
      if (f.kind === 'forbidden') this.readOnly.set(true);
      if (f.kind === 'notFound') this.gone();
      if (f.kind === 'unauthenticated') this.session.expire();
      this.notice.set({ cls: 'banner-error', text: f.message });
    }
  }
}
