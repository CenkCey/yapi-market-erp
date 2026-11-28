import { StockMovement } from '@yapi/shared-client';
import { formatQuantity, toMillis } from '../core/quantity';

const LOCATION_LABELS: Record<string, string> = {
  SHELF_AREA: 'Raf alanı',
  WAREHOUSE: 'Depo',
  TRANSIT: 'Yolda',
  EXTERNAL_OPENING: 'Sistem dışı',
  SUPPLIER: 'Tedarikçi',
  CUSTOMER: 'Müşteri',
  LOSS: 'Fire',
  ADJUSTMENT: 'Düzeltme',
};
const TYPE_LABELS: Record<string, string> = {
  OPENING: 'Açılış', SALE: 'Satış', SALE_REVERSAL: 'Satış iptali', ADJUSTMENT: 'Sayım düzeltmesi',
  TRANSFER_DISPATCH: 'Sevk', TRANSFER_RECEIPT: 'Raf teslimi', TRANSFER_RETURN: 'İade', TRANSFER_LOSS: 'Fire', PURCHASE_RECEIPT: 'Mal kabul',
};

/** Unknown codes (added by later contract versions) are shown raw. */
export const locationLabel = (code: string): string => LOCATION_LABELS[code] ?? code;
export const movementTypeLabel = (type: string): string => TYPE_LABELS[type] ?? type;

export const LOCATION_OPTIONS = Object.entries(LOCATION_LABELS).map(([value, label]) => ({ value, label }));

/** CSS chip class per location; unknown codes get the neutral chip. */
export function locationChipClass(code: string): string {
  switch (code) {
    case 'SHELF_AREA': return 'loc loc-s';
    case 'WAREHOUSE': return 'loc loc-w';
    case 'TRANSIT': return 'loc loc-t';
    case 'EXTERNAL_OPENING': return 'loc loc-x';
    default: return 'loc loc-o';
  }
}

const IST = 'Europe/Istanbul';
const DAY_KEY = new Intl.DateTimeFormat('en-CA', { timeZone: IST, year: 'numeric', month: '2-digit', day: '2-digit' });
/** Store (Europe/Istanbul) calendar day key "2026-11-02" for grouping, the same days the audit filters use. Unparseable input groups under itself. */
export function dayKey(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : DAY_KEY.format(d);
}

const DAY = new Intl.DateTimeFormat('tr-TR', { dateStyle: 'full', timeZone: IST });
const TIME = new Intl.DateTimeFormat('tr-TR', { hour: '2-digit', minute: '2-digit', timeZone: IST });
export const formatDay = (iso: string): string => { const d = new Date(iso); return Number.isNaN(d.getTime()) ? iso : DAY.format(d); };
export const formatClock = (iso: string): string => { const d = new Date(iso); return Number.isNaN(d.getTime()) ? iso : TIME.format(d); };

export interface DayGroup<T extends { occurredAt: string } = StockMovement> { key: string; label: string; rows: T[] }

/** Adjacent movements of the same local day share a group, also across appended pages. */
export function groupByDay<T extends { occurredAt: string }>(items: readonly T[]): DayGroup<T>[] {
  const groups: DayGroup<T>[] = [];
  for (const m of items) {
    const key = dayKey(m.occurredAt);
    const last = groups[groups.length - 1];
    if (last && last.key === key) last.rows.push(m);
    else groups.push({ key, label: formatDay(m.occurredAt), rows: [m] });
  }
  return groups;
}

/** Quantity text; with a location filter signed from that location's point of view (+ into it, - out of it). */
export function movementQuantity(m: Pick<StockMovement, 'from' | 'to' | 'quantity'>, location?: string): string {
  const text = formatQuantity(m.quantity);
  if (!location || toMillis(m.quantity) === null) return text;
  if (m.to === location && m.from !== location) return `+${text}`;
  if (m.from === location && m.to !== location) return `−${text}`;
  return text;
}

const REF_LABELS: Record<string, string> = { OPENING_BALANCE: 'Açılış', SALE: 'Satış', STOCK_COUNT: 'Sayım', REPLENISHMENT_SHIPMENT: 'Sevk', GOODS_RECEIPT: 'Mal kabul' };
const REF_ROUTES: Record<string, string> = { OPENING_BALANCE: '/stok/acilis', SALE: '/satis', STOCK_COUNT: '/stok/sayim' };

/** Reference link target; null for types without a detail screen (shown as text). */
export function referenceLink(ref: { type: string; id: number }): string[] | null {
  const route = REF_ROUTES[ref.type];
  return route ? [route, String(ref.id)] : null;
}
export function referenceText(ref: { type: string; id: number }): string {
  return `${REF_LABELS[ref.type] ?? ref.type} #${ref.id}`;
}
