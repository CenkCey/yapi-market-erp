import { Injectable, signal } from '@angular/core';
import { ApiError, ProcurementEvent, ProcurementNeed, ProcurementRequestSort } from '@yapi/shared-client';
import { CatalogFailure, describeCatalogFailure } from '../catalog/catalog-common';
import { formatQuantity, toMillis } from '../core/quantity';

/** S3 shipped (W12): conversion is live; kept as a documented switch, no longer read by the UI. */
export const PROCUREMENT_CONVERT_ENABLED = true;
export const PROCUREMENT_PAGE_SIZE = 25;

/** Shared change signal: the detail panel bumps it after a write, the list and the nav badge reload. */
@Injectable({ providedIn: 'root' })
export class ProcurementBus {
  readonly version = signal(0);
  bump(): void {
    this.version.update((v) => v + 1);
  }
}

export type Lane = 'bekleyen' | 'donusen' | 'reddedilen' | 'tumu';
export const LANES: [Lane, string][] = [['bekleyen', 'Bekleyen'], ['donusen', 'Siparişe dönüşen'], ['reddedilen', 'Reddedilen'], ['tumu', 'Tümü']];
export const LANE_STATUS: Record<Lane, ('PENDING_APPROVAL' | 'CONVERTED_TO_PO' | 'REJECTED')[] | undefined> = {
  bekleyen: ['PENDING_APPROVAL'], donusen: ['CONVERTED_TO_PO'], reddedilen: ['REJECTED'], tumu: undefined,
};
export const SORT_PARAMS: Record<string, ProcurementRequestSort> = { yeni: '-createdAt', eski: 'createdAt', durum: 'status' };
export const SORT_LABELS: [string, string][] = [['yeni', 'En yeni'], ['eski', 'En eski'], ['durum', 'Duruma göre']];

export const STATUS_VIEW: Record<string, { label: string; cls: string }> = {
  PENDING_APPROVAL: { label: 'Onay bekliyor', cls: 'badge-warn' },
  CONVERTED_TO_PO: { label: 'Siparişe dönüştü', cls: 'badge-ok' },
  REJECTED: { label: 'Reddedildi', cls: 'badge-off' },
};
export const statusView = (s: string): { label: string; cls: string } => STATUS_VIEW[s] ?? { label: s, cls: 'badge-off' };

const TRIGGERS: Record<string, string> = {
  SALE: 'Satış', SALE_CANCEL: 'Satış iptali', COUNT_APPROVAL: 'Sayım onayı', OPENING: 'Açılış stoku', POLICY_CHANGE: 'Stok politikası değişti',
  VARIANT_ACTIVATION: 'Ürün etkinleştirildi', RECEIPT: 'Mal kabul', REMAINDER_CANCEL: 'Kalan iptali', DISCREPANCY_RESOLUTION: 'Fark çözümü',
  REPLENISHMENT_EDIT: 'Reyon talebi düzenlendi', PO_CLOSE: 'Sipariş kapatıldı', GOODS_RECEIPT: 'Sipariş mal kabulü',
};
export const triggerLabel = (t: string): string => TRIGGERS[t] ?? 'Diğer';

export const REJECT_PRESETS = ['Telefonla sipariş verildi', 'Stok yeterli', 'Ürün kullanımdan kalkıyor', 'Yanlış eşik'];

/** Display of a signed canonical quantity with a real minus sign. */
export function formatSigned(q: string): string {
  const f = formatQuantity(q);
  return f.startsWith('-') ? '−' + f.slice(1) : f;
}

export function eventText(e: ProcurementEvent): string {
  const sup = (s: ProcurementEvent['oldSupplier']) => s?.name ?? 'Seçilmedi';
  switch (e.type) {
    case 'CREATED': return 'Talep oluşturuldu';
    case 'QUANTITY_CHANGED': return `Miktar ${formatQuantity(e.oldQuantity ?? '')} → ${formatQuantity(e.newQuantity ?? '')} olarak değiştirildi`;
    case 'SUPPLIER_CHANGED': return `Tedarikçi ${sup(e.oldSupplier)} → ${sup(e.newSupplier)}`;
    case 'REJECTED': return `Talep reddedildi${e.reason ? ': ' + e.reason : ''}`;
    case 'CONVERTED_TO_PO': return `Siparişe dönüştürüldü${e.purchaseOrderId ? ` (Sipariş #${e.purchaseOrderId})` : ''}`;
    default: return 'Olay';
  }
}

/** Order quantity vs the server-computed suggestion, by exact thousandths (display only). */
export function quantityDelta(quantity: string, suggested: string): { kind: 'none' | 'same' | 'diff'; text: string } {
  const q = toMillis(quantity);
  const s = toMillis(suggested);
  if (q === null || s === null || s === 0n) return { kind: 'none', text: 'Öneri yok' };
  if (q === s) return { kind: 'same', text: 'Öneri ile aynı' };
  const d = q - s;
  const abs = (d < 0n ? -d : d).toString().padStart(4, '0');
  const num = formatQuantity(`${abs.slice(0, -3)}.${abs.slice(-3)}`);
  return { kind: 'diff', text: `Öneri ${formatQuantity(suggested)} · ${d < 0n ? '−' : '+'}${num}` };
}

/** Precheck for the order quantity (UX only; the server is authoritative). */
export function parseOrderQuantity(text: string, allowsFractions: boolean): { value: string | null; error: string | null } {
  const t = text.trim();
  if (!t) return { value: null, error: 'Miktar 0\'dan büyük olmalı.' };
  const m = /^(\d+)(?:[.,](\d*))?$/.exec(t);
  if (!m) return { value: null, error: 'Geçerli bir miktar yazın.' };
  const frac = m[2] ?? '';
  if (frac.length > 3) return { value: null, error: 'En fazla 3 ondalık girin.' };
  if (!allowsFractions && /[1-9]/.test(frac)) return { value: null, error: 'Bu birim kesirli miktar kabul etmez.' };
  const whole = m[1].replace(/^0+(?=\d)/, '') || '0';
  const value = `${whole}.${frac.padEnd(3, '0')}`;
  const millis = toMillis(value)!;
  if (millis <= 0n) return { value: null, error: 'Miktar 0\'dan büyük olmalı.' };
  if (whole.length > 9) return { value: null, error: 'Miktar çok büyük.' };
  return { value, error: null };
}

export interface BridgeRow { key: string; label: string; sign: '' | '−' | '+' | '='; value: string; x: number; w: number; kind: 'solid' | 'hatch' | 'outline' | 'result' }
export interface Bridge {
  rows: BridgeRow[];
  zeroX: number;
  minX: number | null;
  targetX: number | null;
  /** Dashed "with this order" segment on the projected row. */
  ghost: { x: number; w: number; total: string } | null;
  state: 'ok' | 'warn' | 'err' | 'unknown';
  /** Whole thousandths of how far the order overshoots the target; null when it does not. */
  overshoot: string | null;
}

/** Bar geometry from exact thousandths; percentages are only used for CSS widths. The server owns every number. */
export function bridgeOf(need: ProcurementNeed, quantity: string | null): Bridge {
  const n = (q: string | null) => (q === null ? null : toMillis(q));
  const onHand = n(need.onHand) ?? 0n;
  const reserved = n(need.reserved) ?? 0n;
  const committed = n(need.committed) ?? 0n;
  const incoming = n(need.incoming) ?? 0n;
  const projected = n(need.projected) ?? 0n;
  const min = n(need.warehouseMinimum);
  const target = n(need.targetStock);
  const qty = quantity === null ? null : n(quantity);
  const afterReserved = onHand - reserved;
  const afterCommitted = afterReserved - committed;
  const afterIncoming = afterCommitted + incoming;
  const ghostEnd = qty !== null && qty > 0n ? projected + qty : null;
  const spans: { key: string; label: string; sign: BridgeRow['sign']; amount: bigint; from: bigint; to: bigint; kind: BridgeRow['kind'] }[] = [
    { key: 'onHand', label: 'Eldeki', sign: '', amount: onHand, from: 0n, to: onHand, kind: 'solid' },
    { key: 'reserved', label: 'Rezerve', sign: '−', amount: reserved, from: afterReserved, to: onHand, kind: 'hatch' },
    { key: 'committed', label: 'Taahhüt', sign: '−', amount: committed, from: afterCommitted, to: afterReserved, kind: 'hatch' },
    { key: 'incoming', label: 'Gelen sipariş', sign: '+', amount: incoming, from: afterCommitted, to: afterIncoming, kind: 'outline' },
    { key: 'projected', label: 'Öngörülen', sign: '=', amount: projected, from: projected < 0n ? projected : 0n, to: projected < 0n ? 0n : projected, kind: 'result' },
  ];
  const points = [0n, projected, ...spans.flatMap((s) => [s.from, s.to]), ...(min !== null ? [min] : []), ...(target !== null ? [target] : []), ...(ghostEnd !== null ? [ghostEnd] : [])];
  let lo = points.reduce((a, b) => (b < a ? b : a));
  let hi = points.reduce((a, b) => (b > a ? b : a));
  if (hi === lo) hi = lo + 1000n;
  const pad = (hi - lo) / 16n;
  lo -= lo < 0n ? pad : 0n;
  hi += pad;
  const span = Number(hi - lo);
  const pct = (v: bigint) => Math.round((Number(v - lo) / span) * 10000) / 100;
  const rows = spans.map((s) => ({ key: s.key, label: s.label, sign: s.sign, value: s.sign === '=' ? formatSigned(need.projected) : formatQuantity(millisText(s.amount)), x: pct(s.from), w: Math.max(0, pct(s.to) - pct(s.from)), kind: s.kind }));
  const state: Bridge['state'] = min === null ? 'unknown' : projected < 0n ? 'err' : projected < min ? 'warn' : 'ok';
  const ghost = ghostEnd === null ? null : { x: pct(projected), w: pct(ghostEnd) - pct(projected), total: formatSigned(millisText(ghostEnd)) };
  const overshoot = ghostEnd !== null && target !== null && ghostEnd > target ? formatQuantity(millisText(ghostEnd - target)) : null;
  return { rows, zeroX: pct(0n), minX: min === null ? null : pct(min), targetX: target === null ? null : pct(target), ghost, state, overshoot };
}

function millisText(v: bigint): string {
  const neg = v < 0n;
  const d = (neg ? -v : v).toString().padStart(4, '0');
  return `${neg ? '-' : ''}${d.slice(0, -3)}.${d.slice(-3)}`;
}

export const STATE_VIEW = {
  ok: { label: 'Yeterli', cls: 'badge-ok' },
  warn: { label: 'Minimumun altında', cls: 'badge-warn' },
  err: { label: 'Eksiye düşüyor', cls: 'badge-err' },
  unknown: null,
} as const;

/** Formula line copy; the suggested figure itself comes from the server. */
export function formulaLine(need: ProcurementNeed, suggested: string): string {
  const target = toMillis(need.targetStock ?? '');
  const projected = toMillis(need.projected);
  if (need.targetStock === null || target === null) return 'Hedef stok tanımlı değil, öneri 0.';
  if (projected !== null && projected >= target) return 'Öngörülen stok hedefin üzerinde, öneri 0.';
  return `Öneri = hedef ${formatQuantity(need.targetStock)} − öngörülen ${formatSigned(need.projected)} = ${formatQuantity(suggested)}`;
}

export function relativeAge(iso: string, now = Date.now()): string {
  const t = new Date(iso).getTime();
  if (Number.isNaN(t)) return '';
  const min = Math.max(0, Math.floor((now - t) / 60000));
  if (min < 1) return 'şimdi';
  if (min < 60) return `${min} dk önce`;
  if (min < 1440) return `${Math.floor(min / 60)} sa önce`;
  return `${Math.floor(min / 1440)} gün önce`;
}

export type ProcurementConflict = 'stale' | 'invalidState' | 'fraction' | 'notMapped' | 'inactive' | null;
export interface ProcurementFailure extends CatalogFailure {
  pconflict: ProcurementConflict;
}

/** Procurement 409 codes first (spec 7), then the catalog/shared mapper. */
export function describeProcurementFailure(error: unknown): ProcurementFailure {
  const f = describeCatalogFailure(error);
  const code = error instanceof ApiError ? error.code : null;
  const map: Record<string, [ProcurementConflict, string]> = {
    INVALID_STATE_TRANSITION: ['invalidState', 'Bu talep artık beklemede değil. Başka biri reddetti ya da siparişe dönüştürdü.'],
    FRACTION_NOT_ALLOWED: ['fraction', 'Bu birim kesirli miktar kabul etmez. Tam sayı girin.'],
    SUPPLIER_NOT_MAPPED: ['notMapped', 'Bu tedarikçi artık bu ürüne bağlı değil.'],
    SUPPLIER_INACTIVE: ['inactive', 'Bu tedarikçi pasif, seçilemez.'],
  };
  if (code && map[code]) return { ...f, pconflict: map[code][0], message: map[code][1] };
  if (f.conflict === 'stale') return { ...f, pconflict: 'stale', message: 'Talep siz düzenlerken değişti.' };
  if (f.kind === 'busy') return { ...f, pconflict: null, message: 'Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.' };
  if (f.kind === 'network') return { ...f, pconflict: null, message: 'Bağlantı koptu. Kaydedilip kaydedilmediği belli değil; sayfayı yenileyip kontrol edin.' };
  if (f.kind === 'other') return { ...f, pconflict: null, message: 'Beklenmeyen bir hata oluştu. Hiçbir şey kaydedilmedi; yeniden deneyin.' };
  return { ...f, pconflict: null };
}
