import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiClient, DashboardSummary, DashboardUrgentItem } from '@yapi/shared-client';
import { describeFailure } from '../core/error-messages';
import { formatDateOnly, formatTime, formatTry, relativeAge } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { movementTypeLabel } from '../stock/movement-format';
import { SessionService } from '../core/session.service';

export const POLL_MS = 60_000;
type Tone = 'warn' | 'info';
export interface KpiCard {
  key: string; label: string; value: number; unit: string; sub: string; tone: Tone;
  link: string; query?: Record<string, string | string[]>; yours: boolean; top?: boolean; title?: string;
}
const OPEN_REPL = ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'];
const NONE = 'Şu an bekleyen yok.';

export interface UrgentRow { key: string; title: string; sub: string; link: string[] | null; query?: Record<string, string>; }

/** Kind to Turkish title and deep link (client owns wording and routes; the server owns the ranking and the rows). Unknown kinds stay visible without a link. */
export function urgentRow(i: DashboardUrgentItem, now: Date = new Date()): UrgentRow {
  const id = i.targetId;
  let title: string; let link: string[] | null; let query: Record<string, string> | undefined;
  switch (i.kind) {
    case 'REPLENISHMENT_DISCREPANCY': title = `Teslim #${id}: fark çözülmeyi bekliyor`; link = ['/stok/teslimler']; query = { durum: 'fark' }; break;
    case 'RECEIPT_OVERDUE': title = `Sipariş #${id} gecikti`; link = ['/tedarik/siparisler', String(id)]; break;
    case 'STOCK_COUNT_APPROVAL': title = `Sayım #${id}: onay bekliyor`; link = ['/stok/sayim', String(id)]; break;
    case 'REPLENISHMENT_TO_RECEIVE': title = `Teslim #${id}: rafa alınmayı bekliyor`; link = ['/stok/teslimler']; query = { durum: 'yolda' }; break;
    case 'REPLENISHMENT_TO_PREPARE': title = `İkmal #${id}: hazırlanmayı bekliyor`; link = ['/stok/ikmal', String(id)]; break;
    case 'PROCUREMENT_APPROVAL': title = `Satın alma talebi #${id}: onay bekliyor`; link = ['/tedarik/talepler', String(id)]; break;
    case 'RECEIPT_EXPECTED': title = `Sipariş #${id}: teslim bekleniyor`; link = ['/tedarik/siparisler', String(id)]; break;
    default: title = `İş #${id}`; link = null;
  }
  const what = [i.label, i.sku].filter((x): x is string => !!x).join(' · ');
  return { key: `${i.kind}-${id}`, title, sub: [what, relativeAge(i.since, now)].filter(Boolean).join(' · '), link, query };
}

/** Pure card model: every number comes from the server summary; nothing is derived or summed here. */
export function buildCards(s: DashboardSummary, perms: readonly string[]): KpiCard[] {
  const has = (p: string) => perms.includes(p);
  const cards: KpiCard[] = [
    { key: 'shelf', label: 'Kritik raf ürünleri', value: s.criticalShelfSkus, unit: 'SKU', sub: s.criticalShelfSkus ? 'Rafta eşik altı ürün' : NONE, tone: 'warn', link: '/stok', query: { belowMinimum: 'shelf' }, yours: has('Replenishment.Receive') },
    { key: 'wh', label: 'Kritik depo ürünleri', value: s.criticalWarehouseSkus, unit: 'SKU', sub: s.criticalWarehouseSkus ? 'Depoda eşik altı (hesaplanan stok)' : NONE, tone: 'warn', link: '/stok', query: { belowMinimum: 'warehouse' }, yours: false },
    { key: 'repl', label: 'Açık iç ikmal', value: s.openReplenishmentRequests, unit: 'talep', sub: s.openReplenishmentRequests ? 'Rafa taşınmayı bekleyen talepler' : NONE, tone: 'info', link: '/stok/ikmal', query: { durum: OPEN_REPL }, yours: has('Replenishment.Fulfil') || has('Replenishment.Receive') },
    { key: 'proc', label: 'Onay bekleyen tedarik', value: s.pendingProcurementRequests, unit: 'talep', sub: s.pendingProcurementRequests ? 'Onay bekleyen satın alma talepleri' : NONE, tone: 'warn', link: '/tedarik/talepler', query: { durum: 'bekleyen' }, yours: has('Procurement.Approve') },
    { key: 'recv', label: 'Beklenen mal kabul', value: s.expectedReceipts, unit: 'sipariş', sub: `${s.openPurchaseOrders} açık siparişin ${s.expectedReceipts} tanesi yolda`, tone: 'info', link: '/tedarik/siparisler', query: { durum: 'acik' }, yours: has('GoodsReceipt.Confirm') },
    { key: 'sales', label: 'Bugünkü satışlar (simüle)', value: s.todaySalesCount, unit: 'satış', sub: formatTry(s.todaySalesTotal), tone: 'info', link: '/satis', yours: false, title: 'Simüle satış tutarı; fatura veya ödeme değildir.' },
  ];
  // Display emphasis only: the user's own work first (stable, DOM order equals visual order).
  const rank = ['proc', 'repl', 'recv', 'shelf']; // Approve holders get card 4 first
  const mine = cards.filter((c) => c.yours).sort((a, b) => rank.indexOf(a.key) - rank.indexOf(b.key));
  if (mine.length > 0 && mine.length < cards.length) mine[0].top = true; // one badge only: emphasis is not diluted
  return [...mine, ...cards.filter((c) => !c.yours)];
}

/** `/panel`: "Bugün" board, one summary call (W02).  "Acil işlemler" and "Son stok hareketleri" come from the same summary call (ADR-051); ranking and permission filtering are the server's. */
@Component({ selector: 'app-dashboard', imports: [RouterLink], templateUrl: './dashboard.html' })
export class DashboardComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private seq = 0;
  private failures = 0;

  protected readonly state = signal<'loading' | 'ready' | 'error' | 'forbidden'>('loading');
  protected readonly summary = signal<DashboardSummary | null>(null);
  protected readonly stale = signal(false);
  protected readonly updated = signal('');
  protected readonly refreshNote = signal('');
  protected readonly storeDay = computed(() => { const s = this.summary(); return s ? formatDateOnly(s.storeDate) : ''; });
  protected readonly cards = computed(() => { const s = this.summary(); return s ? buildCards(s, this.session.currentUser()?.permissions ?? []) : []; });
  protected readonly urgentRows = computed(() => this.summary()?.urgent?.items.map((i) => urgentRow(i)) ?? []);
  protected readonly urgentMore = computed(() => { const u = this.summary()?.urgent; return u && u.totalCount > u.items.length ? u.totalCount - u.items.length : 0; });
  protected readonly movements = computed(() => this.summary()?.recentMovements?.slice(0, 6) ?? []);
  protected readonly typeLabel = movementTypeLabel;
  protected readonly qty = formatQuantity;
  protected readonly age = relativeAge;
  protected readonly slots = [1, 2, 3, 4, 5, 6];

  constructor() {
    const id = setInterval(() => {
      // Paused while hidden or after two failed polls; manual Yenile restarts it.
      if (document.visibilityState === 'visible' && this.failures < 2) void this.load(false);
    }, POLL_MS);
    inject(DestroyRef).onDestroy(() => clearInterval(id));
  }

  ngOnInit(): void { void this.load(true); }

  protected async load(initial: boolean, manual = false): Promise<void> {
    const seq = ++this.seq;
    if (initial) this.state.set('loading');
    if (manual) this.failures = 0;
    try {
      const s = await this.api.getDashboardSummary();
      if (seq !== this.seq) return;
      this.failures = 0;
      this.summary.set(s);
      this.stale.set(false);
      this.updated.set(formatTime(new Date()));
      this.state.set('ready');
      if (manual) this.refreshNote.set(`Panel güncellendi, son güncelleme ${this.updated()}.`);
    } catch (error) {
      if (seq !== this.seq) return;
      this.failures++;
      if (this.summary() && this.state() === 'ready') { this.stale.set(true); if (manual) this.refreshNote.set('Panel yenilenemedi.'); return; }
      this.state.set(describeFailure(error).kind === 'forbidden' ? 'forbidden' : 'error');
    }
  }
}
