import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, PurchaseOrder, newIdempotencyKey } from '@yapi/shared-client';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { isOpenPo, poStatusView } from './po-common';
import { NOTE_MAX, ReceiptFailure, RowInput, buildLines, checkRow, describeReceiptFailure, emptyRow, receiptBar } from './po-receipt-common';

const fqCanon = (m: bigint): string => formatQuantity(millisToCanonical(m));

/** `/tedarik/siparisler/:id/mal-kabul`: one confirm POST = one receipt; the draft lives only in memory (W13 D2). */
@Component({ selector: 'app-po-receipt', imports: [RouterLink, ModalDirective], templateUrl: './po-receipt.html' })
export class PoReceiptComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private etag = '';
  private key = newIdempotencyKey();
  private keyFor = '';
  private done = false;

  protected readonly fq = formatQuantity;
  protected readonly zero = 0n;
  protected toM(q: string): bigint { return toMillis(q) ?? 0n; }
  protected readonly status = poStatusView;
  protected readonly noteMax = NOTE_MAX;
  protected readonly state = signal<'loading' | 'ready' | 'notFound' | 'error'>('loading');
  protected readonly po = signal<PurchaseOrder | null>(null);
  protected readonly rows = signal<Record<number, RowInput>>({});
  protected readonly note = signal('');
  protected readonly submitted = signal(false);
  protected readonly confirmOpen = signal(false);
  protected readonly saving = signal(false);
  protected readonly failure = signal<ReceiptFailure | null>(null);
  protected readonly leaveAsk = signal(false);
  protected readonly changed = signal<Record<number, string>>({});

  protected readonly canReceive = computed(() => !!this.session.currentUser()?.permissions.includes('GoodsReceipt.Confirm'));
  protected readonly receivable = computed(() => isOpenPo(this.po()?.status ?? ''));
  protected readonly openLines = computed(() => (this.po()?.lines ?? []).filter((l) => (toMillis(l.openQuantity) ?? 0n) > 0n));
  protected readonly checks = computed(() => new Map(this.openLines().map((l) => [l.lineId, checkRow(l, this.rows()[l.lineId] ?? emptyRow)])));
  protected readonly lines = computed(() => buildLines(this.openLines(), this.rows()));
  protected readonly invalid = computed(() => [...this.checks().values()].some((c) => c.error || c.reasonError));
  protected readonly errorCount = computed(() => [...this.checks().values()].filter((c) => c.error || c.reasonError).length);
  protected readonly acceptedCount = computed(() => this.lines().filter((l) => (toMillis(l.acceptedQuantity) ?? 0n) > 0n).length);
  protected readonly rejectedCount = computed(() => this.lines().filter((l) => (toMillis(l.rejectedQuantity) ?? 0n) > 0n).length);
  protected readonly outcome = computed(() => {
    if (this.acceptedCount() === 0) return 'Hiçbir ürün depoya girmeyecek. Yalnızca red kaydedilir; sipariş durumu değişmez.';
    const acc = new Map(this.lines().map((l) => [l.lineId, toMillis(l.acceptedQuantity) ?? 0n]));
    const all = this.openLines().every((l) => (toMillis(l.openQuantity) ?? 0n) - (acc.get(l.lineId) ?? 0n) === 0n);
    return all ? 'Sipariş tamamlanacak.' : 'Sipariş kısmen teslim alınmış olacak.';
  });
  protected readonly summary = computed(() => this.lines().map((l) => ({ l, line: this.po()!.lines.find((x) => x.lineId === l.lineId)! })));
  protected readonly hasInput = computed(() => Object.values(this.rows()).some((r) => r.acc.trim() !== '' || r.rej.trim() !== ''));
  protected readonly dockHint = computed(() => this.errorCount() > 0 ? '' : !this.hasInput() || this.lines().length === 0 ? 'Henüz miktar girilmedi.' : '');
  protected readonly blocked = computed(() => this.lines().length === 0 || this.invalid());
  protected readonly receivedStale = computed(() => ['stale', 'invalidState'].includes(this.failure()?.tag ?? ''));
  protected focusFirstError(): void { document.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(); }

  protected after(openQuantity: string, accepted: bigint): string { return formatQuantity(millisToCanonical((toMillis(openQuantity) ?? 0n) - accepted)); }
  protected bar(openQuantity: string, acc: bigint, rej: bigint) { return receiptBar(toMillis(openQuantity) ?? 0n, acc, rej); }

  hasUnsaved(): boolean {
    return !this.done && (Object.values(this.rows()).some((r) => r.acc.trim() !== '' || r.rej.trim() !== '') || this.note().trim() !== '');
  }
  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => void this.load());
  }
  protected get id(): number { return Number(this.route.snapshot.paramMap.get('id')); }

  protected async load(keepDraft = false): Promise<void> {
    const id = this.id;
    if (!/^[1-9]\d{0,15}$/.test(String(id)) || !Number.isSafeInteger(id)) { this.state.set('notFound'); return; }
    const seq = ++this.seq;
    if (!keepDraft) this.state.set('loading');
    try {
      const r = await this.api.getPurchaseOrder(id);
      if (seq !== this.seq) return;
      const marks: Record<number, string> = {};
      if (keepDraft) {
        for (const l of r.value.lines) {
          const old = this.po()?.lines.find((x) => x.lineId === l.lineId);
          if (old && old.openQuantity !== l.openQuantity) marks[l.lineId] = `Açık miktar değişti: ${formatQuantity(old.openQuantity)} → ${formatQuantity(l.openQuantity)}`;
        }
      }
      this.changed.set(marks);
      this.etag = r.etag;
      this.po.set(r.value);
      this.state.set('ready');
    } catch (error) {
      if (seq !== this.seq) return;
      this.state.set(describeReceiptFailure(error).tag === 'notFound' ? 'notFound' : 'error');
    }
  }

  protected set(lineId: number, patch: Partial<RowInput>): void {
    this.rows.update((r) => ({ ...r, [lineId]: { ...(r[lineId] ?? emptyRow), ...patch } }));
  }
  protected full(lineId: number, open: string): void {
    this.set(lineId, { acc: formatQuantity(open).replace(/\./g, ''), rej: '', reason: '' });
  }
  protected clear(lineId: number): void { this.set(lineId, { ...emptyRow }); }
  protected focusNext(event: Event, index: number): void {
    event.preventDefault(); // Enter never submits: the booking is irreversible
    document.querySelectorAll<HTMLInputElement>('input[data-acc]')[index + 1]?.focus();
  }

  protected openConfirm(): void {
    this.submitted.set(true);
    if (this.lines().length === 0 || this.invalid()) {
      setTimeout(() => document.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus());
      return;
    }
    this.failure.set(null);
    this.confirmOpen.set(true);
  }

  protected async confirm(): Promise<void> {
    const p = this.po();
    if (!p || this.saving() || this.failure()?.tag === 'keyReused') return;
    const lines = this.lines();
    const note = this.note().trim() || undefined;
    // Key bound to body + etag: same body retries replay, any edit gets a new key.
    const bound = JSON.stringify({ lines, note, etag: this.etag });
    if (bound !== this.keyFor) { this.key = newIdempotencyKey(); this.keyFor = bound; }
    this.saving.set(true);
    this.failure.set(null);
    try {
      const res = await this.api.createGoodsReceipt(p.purchaseOrderId, lines, this.etag, this.key, note);
      this.done = true;
      const rej = this.summary().filter((s) => this.toM(s.l.rejectedQuantity) > 0n);
      const oneUnit = new Set(rej.map((s) => s.line.unit.unitId)).size === 1;
      const rejectedQty = oneUnit ? fqCanon(rej.reduce((a, s) => a + this.toM(s.l.rejectedQuantity), 0n)) : null;
      const receipt = { accepted: this.acceptedCount(), rejectedLines: this.rejectedCount(), rejectedQty, status: res.value.status };
      await this.router.navigate(['/tedarik/siparisler', p.purchaseOrderId], { replaceUrl: true, state: { receipt } });
    } catch (error) {
      const f = describeReceiptFailure(error);
      this.failure.set(f);
      if (f.tag === 'notFound') { this.confirmOpen.set(false); this.state.set('notFound'); }
    } finally {
      this.saving.set(false);
    }
  }

  /** STALE/invalid state: re-GET, keep typed values per line; the changed etag yields a new key on the next confirm. */
  protected async reload(): Promise<void> {
    this.confirmOpen.set(false);
    this.failure.set(null);
    await this.load(true);
  }
  protected back(): void {
    if (this.hasUnsaved()) this.leaveAsk.set(true);
    else void this.router.navigate(['/tedarik/siparisler', this.id]);
  }
  protected leave(): void { this.done = true; this.leaveAsk.set(false); void this.router.navigate(['/tedarik/siparisler', this.id]); }
}
