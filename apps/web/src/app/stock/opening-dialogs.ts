import { Component, input, output, signal } from '@angular/core';
import { DraftSummary } from './opening-draft';
import { ModalDirective } from './modal.directive';
import { PostDialog } from './opening-store';

/** Irreversible-action confirmation (ADR-046): states it cannot be undone, needs the checkbox, never auto-submits. */
@Component({
  selector: 'app-confirm-post-dialog',
  imports: [ModalDirective],
  template: `
    <div class="modal-scrim" (click)="onScrim($event)">
      <div class="modal" role="alertdialog" aria-modal="true" aria-labelledby="cf-title" aria-describedby="cf-desc" appModal
        [busy]="dialog().phase === 'busy'" [attr.aria-busy]="dialog().phase === 'busy' ? 'true' : null" (dismissed)="dismiss.emit()">
        <h2 id="cf-title">
          <span class="lockmark"><svg class="ico" viewBox="0 0 24 24" aria-hidden="true"><path d="M6 11h12v9H6zM8 11V8a4 4 0 0 1 8 0v3" /></svg></span>
          Açılış #{{ documentId() }} kesinleştirilsin mi?
        </h2>
        <div class="facts">
          <div class="fact"><small>Varyant</small><b>{{ summary().variants }}</b></div>
          <div class="fact"><small><span class="loc loc-s">Raf alanı</span></small><b>{{ summary().shelfLines }}</b> <span class="muted">satır</span></div>
          <div class="fact"><small><span class="loc loc-w">Depo</span></small><b>{{ summary().warehouseLines }}</b> <span class="muted">satır</span></div>
        </div>
        @if (summary().unitTotals.length > 0) {
          <p class="units">Birim toplamları:
            @for (t of summary().unitTotals; track t.unit; let last = $last) { <b>{{ t.unit }} {{ t.total }}</b>@if (!last) { · } }
          </p>
        }
        <div class="final" id="cf-desc">
          <b>Bu işlem geri alınamaz.</b>
          <ul>
            <li>{{ summary().lines }} satırın her biri stok defterine bir <strong>Açılış</strong> hareketi olarak yazılır; raf ve depo bakiyeleri hemen değişir.</li>
            <li>Kesinleşen belge düzenlenemez, iptal edilemez. Bu varyantların raf ve depo açılışı bir daha yapılamaz.</li>
            @if (summary().inactive.length > 0) {
              <li>{{ summary().inactive.length }} pasif varyant ({{ inactiveSkus() }}) dahil.</li>
            }
          </ul>
        </div>
        @if (dialog().error) {
          <div class="alert alert-info" role="alert"><span>{{ dialog().error }}</span></div>
        }
        <label class="ack">
          <input type="checkbox" [checked]="acked()" (change)="acked.set($any($event.target).checked)" />
          <span>Miktarları kontrol ettim. Kesinleştirmenin geri alınamayacağını anlıyorum.</span>
        </label>
        <div class="modal-acts">
          <button type="button" class="btn btn-secondary" data-autofocus [disabled]="dialog().phase === 'busy'" (click)="dismiss.emit()">Vazgeç</button>
          <button type="button" class="btn btn-primary" [attr.aria-disabled]="canConfirm() ? null : 'true'" (click)="onConfirm()">
            <svg class="ico" viewBox="0 0 24 24" aria-hidden="true"><path d="M6 11h12v9H6zM8 11V8a4 4 0 0 1 8 0v3" /></svg>
            @if (dialog().phase === 'busy') { Kesinleştiriliyor… } @else if (dialog().phase === 'error') { Tekrar dene } @else { {{ summary().lines }} satırı kesinleştir }
          </button>
        </div>
      </div>
    </div>
  `,
})
export class ConfirmPostDialogComponent {
  readonly documentId = input.required<number>();
  readonly summary = input.required<DraftSummary>();
  readonly dialog = input.required<PostDialog>();
  readonly confirm = output<void>();
  readonly dismiss = output<void>();
  protected readonly acked = signal(false);

  protected canConfirm(): boolean {
    const d = this.dialog();
    return this.acked() && d.phase !== 'busy' && (d.phase !== 'error' || d.retryReady);
  }

  protected inactiveSkus(): string {
    return this.summary().inactive.map((r) => r.sku).join(', ');
  }

  protected onConfirm(): void {
    if (this.canConfirm()) this.confirm.emit();
  }

  protected onScrim(event: MouseEvent): void {
    if (event.target === event.currentTarget && this.dialog().phase !== 'busy') this.dismiss.emit();
  }
}

/** Small confirm for discarding a draft: the document is kept as "İptal edildi", stock does not change. */
@Component({
  selector: 'app-cancel-draft-dialog',
  imports: [ModalDirective],
  template: `
    <div class="modal-scrim" (click)="onScrim($event)">
      <div class="modal modal-sm" role="alertdialog" aria-modal="true" aria-labelledby="cd-title" aria-describedby="cd-desc" appModal
        [busy]="busy()" [attr.aria-busy]="busy() ? 'true' : null" (dismissed)="dismiss.emit()">
        <h2 id="cd-title">Taslak iptal edilsin mi?</h2>
        <p id="cd-desc">Belge silinmez, "İptal edildi" olarak saklanır. Stok değişmez.@if (unsaved()) { Kaydedilmemiş değişiklikler de atılır. }</p>
        <div class="modal-acts">
          <button type="button" class="btn btn-secondary" data-autofocus [disabled]="busy()" (click)="dismiss.emit()">Vazgeç</button>
          <button type="button" class="btn btn-danger" [attr.aria-disabled]="busy() ? 'true' : null" (click)="onConfirm()">
            @if (busy()) { İptal ediliyor… } @else { Taslağı iptal et }
          </button>
        </div>
      </div>
    </div>
  `,
})
export class CancelDraftDialogComponent {
  readonly busy = input(false);
  readonly unsaved = input(false);
  readonly confirm = output<void>();
  readonly dismiss = output<void>();

  protected onConfirm(): void {
    if (!this.busy()) this.confirm.emit();
  }

  protected onScrim(event: MouseEvent): void {
    if (event.target === event.currentTarget && !this.busy()) this.dismiss.emit();
  }
}
