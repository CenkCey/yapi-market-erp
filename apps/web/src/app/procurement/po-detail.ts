import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, PurchaseOrder, newIdempotencyKey } from '@yapi/shared-client';
import { fieldMessage } from '../catalog/catalog-common';
import { addDays, formatDateOnly, formatDateTime, storeToday } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { CLOSE_PRESETS, PoFailure, REASON_MAX, closeOutcome, describePoFailure, isOpenPo, lineBar, poStatusView, poTotals, shipmentDateError, shipmentTiming, shipmentView } from './po-common';

/** `/tedarik/siparisler/:id`: order detail + Manager-only close dialog (W12 6, 7). ETag comes from the GET and is chained through the close. */
@Component({ selector: 'app-po-detail', imports: [RouterLink, ModalDirective], templateUrl: './po-detail.html' })
export class PoDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private etag = '';
  private key = newIdempotencyKey();
  private keyReason: string | null = null;
  /** Typed reason survives a stale reload so the dialog can reopen prefilled. */
  private keptReason = '';

  protected readonly presets = CLOSE_PRESETS;
  protected readonly reasonMax = REASON_MAX;
  protected readonly fq = formatQuantity;
  protected readonly status = poStatusView;
  protected readonly when = formatDateTime;
  protected readonly bar = lineBar;
  protected readonly shipView = shipmentView;
  protected readonly dateOnly = formatDateOnly;
  protected readonly today = storeToday();
  protected readonly minDate = addDays(this.today, -366);
  protected readonly maxDate = addDays(this.today, 366);
  protected readonly quick: [string, number][] = [['Bugün', 0], ['Yarın', 1], ['+3 gün', 3], ['+1 hafta', 7]];

  // ---- shipment (informational, W02 spec 1.4) ----
  protected readonly shipEdit = signal(false);
  protected readonly shipStatus = signal('AWAITING_SHIPMENT');
  protected readonly shipDate = signal('');
  protected readonly shipDateError = signal<string | null>(null);
  protected readonly shipSaving = signal(false);
  protected readonly shipFailure = signal<PoFailure | null>(null);
  protected readonly shipSaved = signal(false);
  protected readonly shipNote = signal('');
  protected readonly canShip = computed(() => !!this.session.currentUser()?.permissions.includes('Procurement.Approve'));
  protected readonly timing = computed(() => { const p = this.po(); return shipmentTiming(p?.status ?? '', p?.expectedDeliveryDate ?? null, this.today); });

  protected readonly state = signal<'loading' | 'ready' | 'notFound' | 'error'>('loading');
  protected readonly loadMessage = signal('');
  protected readonly po = signal<PurchaseOrder | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly staleNote = signal<string | null>(null);
  protected readonly closeOpen = signal(false);
  protected readonly reason = signal('');
  protected readonly reasonError = signal<string | null>(null);
  protected readonly closing = signal(false);
  protected readonly confirmDiscard = signal(false);
  protected readonly closeFailure = signal<PoFailure | null>(null);

  protected readonly canClose = computed(() => !!this.session.currentUser()?.permissions.includes('PO.CloseShort'));
  protected readonly canReceive = computed(() => !!this.session.currentUser()?.permissions.includes('GoodsReceipt.Confirm'));
  protected readonly canCatalog = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Read'));
  protected readonly open = computed(() => isOpenPo(this.po()?.status ?? ''));
  protected readonly outcome = computed(() => closeOutcome(this.po()?.lines ?? []));
  protected readonly totals = computed(() => poTotals(this.po()?.lines ?? []));

  hasUnsaved(): boolean {
    return (this.closeOpen() && this.reason().trim() !== '' && !this.closing()) || (this.shipEdit() && this.shipDirty());
  }
  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    const hs = history.state as { created?: number; receipt?: { accepted: number; rejectedLines: number; rejectedQty?: string | null; status: string } } | null;
    const created = hs?.created;
    const receipt = hs?.receipt;
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((p) => {
      const id = p.get('id') ?? '';
      if (!/^[1-9]\d{0,15}$/.test(id) || !Number.isSafeInteger(Number(id))) {
        this.state.set('notFound');
        return;
      }
      void this.load(Number(id)).then(() => {
        if (typeof created === 'number' && this.po()) {
          this.notice.set(`Sipariş #${id} oluşturuldu. ${created} talep siparişe dönüştü.`);
          document.getElementById('po-title')?.focus();
        } else if (receipt && this.po()) {
          const outcome = receipt.status === 'COMPLETED' ? '' : receipt.accepted > 0 ? 'Sipariş kısmen teslim alındı, kalan miktarlar hâlâ bekleniyor.' : 'Hiçbir ürün depoya girmedi; sipariş durumu aynı.';
          this.notice.set(`Mal kabul kaydedildi. ${receipt.accepted} kalem depoya girdi.${receipt.rejectedLines > 0 ? ` ${receipt.rejectedLines} kalemde red var: ${receipt.rejectedQty ? receipt.rejectedQty + ' adet ' : ''}stoğa girmedi, siparişte açık kalıyor.` : ''} ${outcome}`);
          document.getElementById('po-title')?.focus();
        }
      });
    });
  }

  protected get id(): number {
    return Number(this.route.snapshot.paramMap.get('id'));
  }

  protected async load(id = this.id, skeleton = true): Promise<void> {
    const seq = ++this.seq;
    if (skeleton) this.state.set('loading');
    this.notice.set(null);
    try {
      const r = await this.api.getPurchaseOrder(id);
      if (seq !== this.seq) return;
      this.etag = r.etag;
      this.po.set(r.value);
      this.state.set('ready');
    } catch (error) {
      if (seq !== this.seq) return;
      const f = describePoFailure(error, 'close');
      if (f.tag === 'notFound') this.state.set('notFound');
      else {
        this.loadMessage.set(f.tag === 'forbidden' ? 'Bu siparişi görüntüleme yetkiniz yok.' : 'Sipariş yüklenemedi.');
        this.state.set('error');
      }
    }
  }

  private shipDirty(): boolean {
    const p = this.po();
    return !!p && (this.shipStatus() !== p.shipmentStatus || this.shipDate() !== (p.expectedDeliveryDate ?? ''));
  }
  protected openShip(): void {
    const p = this.po();
    if (!p || !this.canShip() || !this.open()) return;
    this.shipStatus.set(p.shipmentStatus === 'IN_TRANSIT' ? 'IN_TRANSIT' : 'AWAITING_SHIPMENT');
    this.shipDate.set(p.expectedDeliveryDate ?? '');
    this.shipDateError.set(null);
    this.shipFailure.set(null);
    this.shipSaved.set(false);
    this.shipNote.set('');
    this.shipEdit.set(true);
    setTimeout(() => document.querySelector<HTMLElement>('input[name=ship-status]:checked')?.focus());
  }
  protected cancelShip(): void {
    if (this.shipSaving()) return;
    this.shipEdit.set(false);
    setTimeout(() => document.getElementById('ship-edit-btn')?.focus());
  }
  protected setShipDate(v: string): void { this.shipDate.set(v); this.shipDateError.set(null); }
  protected quickDate(n: number): void { this.setShipDate(addDays(this.today, n)); }

  protected async saveShip(event?: Event): Promise<void> {
    event?.preventDefault();
    const p = this.po();
    if (!p || this.shipSaving()) return;
    const err = shipmentDateError(this.shipDate(), this.today);
    if (err) { this.shipDateError.set(err); document.getElementById('ship-date')?.focus(); return; }
    if (!this.shipDirty()) { this.cancelShip(); return; } // untouched: skip the call (it would bump the etag)
    this.shipSaving.set(true);
    this.shipFailure.set(null);
    try {
      const res = await this.api.setPurchaseOrderShipment(p.purchaseOrderId, this.shipStatus() as 'AWAITING_SHIPMENT' | 'IN_TRANSIT', this.shipDate() || null, this.etag);
      this.etag = res.etag;
      this.po.set(res.value);
      this.shipEdit.set(false);
      this.shipSaved.set(true);
      this.shipNote.set('Sevkiyat bilgisi kaydedildi.');
      setTimeout(() => document.getElementById('ship-edit-btn')?.focus());
    } catch (error) {
      const f = describePoFailure(error, 'shipment');
      if (f.tag === 'validation') {
        const m = fieldMessage(f.fieldErrors, 'expectedDeliveryDate');
        if (m !== null) this.shipDateError.set('Geçerli bir tarih girin.');
        else this.shipFailure.set(f);
      } else if (f.tag === 'notFound') this.state.set('notFound');
      else this.shipFailure.set(f);
    } finally {
      this.shipSaving.set(false);
    }
  }
  /** Re-GET but keep the typed values so one click saves again; a closed order turns the card read-only. */
  protected async reloadShip(): Promise<void> {
    const keep = { s: this.shipStatus(), d: this.shipDate() };
    const wasInvalid = this.shipFailure()?.tag === 'invalidState';
    await this.load(this.id, false);
    this.shipFailure.set(null);
    if (wasInvalid || !this.open()) { this.shipEdit.set(false); return; }
    this.shipStatus.set(keep.s);
    this.shipDate.set(keep.d);
    this.shipNote.set('Güncel hali yüklendi. Girdiğiniz değerler korundu.');
    setTimeout(() => document.querySelector<HTMLElement>('input[name=ship-status]:checked')?.focus());
  }

  // ---- close ----
  protected openClose(): void {
    if (!this.canClose() || !this.open()) return;
    this.reason.set(this.keptReason);
    this.reasonError.set(null);
    this.closeFailure.set(null);
    this.confirmDiscard.set(false);
    this.key = newIdempotencyKey();
    this.keyReason = null;
    this.closeOpen.set(true);
  }
  protected requestClose(): void {
    if (this.closing()) return;
    if (this.reason().trim() !== '') this.confirmDiscard.set(true);
    else this.closeOpen.set(false);
  }
  protected discard(): void {
    this.keptReason = '';
    this.confirmDiscard.set(false);
    this.closeOpen.set(false);
  }
  protected setReason(v: string): void {
    this.reason.set(v);
    this.reasonError.set(null);
  }

  protected async submitClose(event?: Event): Promise<void> {
    event?.preventDefault();
    const p = this.po();
    const text = this.reason().trim();
    if (!p || this.closing() || this.closeFailure()?.tag === 'keyReused') return;
    if (!text) { this.reasonError.set('Gerekçe yazın.'); return; }
    if (text.length > REASON_MAX) { this.reasonError.set('En fazla 500 karakter.'); return; }
    // Same reason = same key (safe retry); a changed reason = new key.
    if (text !== this.keyReason) { this.key = newIdempotencyKey(); this.keyReason = text; }
    this.closing.set(true);
    this.closeFailure.set(null);
    try {
      const res = await this.api.closePurchaseOrder(p.purchaseOrderId, text, this.etag, this.key);
      this.etag = res.etag;
      this.po.set(res.value);
      this.keptReason = '';
      this.closeOpen.set(false);
      this.staleNote.set(null);
      this.notice.set(res.value.status === 'CANCELLED'
        ? "Sipariş iptal edildi. Beklenen miktarlar 'Yolda' sayımından çıkarıldı."
        : "Sipariş eksik kapatıldı. Teslim alınmayan miktarlar 'Yolda' sayımından çıkarıldı.");
      setTimeout(() => document.getElementById('po-title')?.focus());
    } catch (error) {
      const f = describePoFailure(error, 'close');
      if (f.tag === 'validation' && fieldMessage(f.fieldErrors, 'reason') !== null) this.reasonError.set('Geçerli bir gerekçe yazın.');
      else if (f.tag === 'stale' || f.tag === 'precondition') {
        this.keptReason = text;
        this.closeOpen.set(false);
        this.staleNote.set(f.tag === 'stale' ? f.message : 'Sayfayı yenileyin.');
      } else if (f.tag === 'invalidState') {
        this.closeOpen.set(false);
        await this.load(p.purchaseOrderId, false);
        this.staleNote.set(f.message);
      } else if (f.tag === 'notFound') {
        this.closeOpen.set(false);
        this.state.set('notFound');
      } else this.closeFailure.set(f);
    } finally {
      this.closing.set(false);
    }
  }

  protected async refresh(): Promise<void> {
    this.staleNote.set(null);
    await this.load(this.id, false);
  }

  protected back(): void {
    void this.router.navigate(['/tedarik/siparisler']);
  }
}
