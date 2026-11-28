import { ApiError, GoodsReceiptLineInput, PurchaseOrderLine } from '@yapi/shared-client';
import { millisToCanonical, toMillis } from '../core/quantity';
import { PoFailure, describePoFailure } from './po-common';

export const NOTE_MAX = 500;
export interface RowInput { acc: string; rej: string; reason: string }
export const emptyRow: RowInput = { acc: '', rej: '', reason: '' };

/** Typed text ("8,5") to thousandths; '' = zero; null = invalid (negative, > 3 decimals, > 999999999.999). */
export function parseQty(text: string): bigint | null {
  const t = text.trim().replace(',', '.');
  if (t === '') return 0n;
  if (!/^\d{1,9}(\.\d{1,3})?$/.test(t)) return null;
  return toMillis(t);
}

export interface RowCheck { acc: bigint; rej: bigint; error: string | null; reasonError: string | null }

/** UX precheck only; the server decides. */
export function checkRow(l: PurchaseOrderLine, r: RowInput): RowCheck {
  const acc = parseQty(r.acc), rej = parseQty(r.rej);
  const bad = (error: string): RowCheck => ({ acc: 0n, rej: 0n, error, reasonError: null });
  if (acc === null || rej === null) return bad('Geçerli bir miktar girin (en fazla 3 ondalık).');
  if (!l.unit.allowsFractionalQuantity && (acc % 1000n !== 0n || rej % 1000n !== 0n)) return bad('Bu birim ondalık kabul etmiyor. Tam sayı girin.');
  const open = toMillis(l.openQuantity) ?? 0n;
  if (acc + rej > open) {
    const o = millisToCanonical(open).replace(/\.?0+$/, '').replace('.', ',');
    return bad(`Açık miktardan (${o}) fazla: kabul ve red toplamı en fazla ${o} olabilir.`);
  }
  return { acc, rej, error: null, reasonError: rej > 0n && r.reason.trim() === '' ? 'Red nedeni zorunlu.' : null };
}

/** Rows with accepted+rejected > 0 only; reason only when rejected > 0. */
export function buildLines(lines: PurchaseOrderLine[], rows: Record<number, RowInput>): GoodsReceiptLineInput[] {
  const out: GoodsReceiptLineInput[] = [];
  for (const l of lines) {
    const row = rows[l.lineId] ?? emptyRow;
    const c = checkRow(l, row);
    if (c.acc + c.rej === 0n) continue;
    const item: GoodsReceiptLineInput = { lineId: l.lineId, acceptedQuantity: millisToCanonical(c.acc), rejectedQuantity: millisToCanonical(c.rej) };
    out.push(c.rej > 0n ? { ...item, rejectReason: row.reason.trim() } : item);
  }
  return out;
}

/** Display-only split of the open quantity in whole percent. */
export function receiptBar(open: bigint, acc: bigint, rej: bigint): { acc: number; rej: number } {
  if (open <= 0n) return { acc: 0, rej: 0 };
  // Non-zero segments keep a visible minimum width; numbers stay truthful in aria/text.
  const seg = (v: bigint) => (v > 0n ? Math.max(4, Math.min(100, Number((v * 100n) / open))) : 0);
  const r = seg(rej);
  return { acc: Math.min(seg(acc), 100 - r), rej: r };
}

export type ReceiptTag = PoFailure['tag'] | 'exceeds';
export interface ReceiptFailure extends Omit<PoFailure, 'tag'> { tag: ReceiptTag }

const COPY: Partial<Record<ReceiptTag, string>> = {
  stale: 'Sipariş siz bakarken değişti (örneğin sevkiyat bilgisi güncellendi, başka bir mal kabul ya da kapatma). Kayıt yapılmadı.',
  exceeds: 'Bir kalemde kabul ve red toplamı açık miktarı aşıyor. Kayıt yapılmadı.',
  invalidState: 'Sipariş artık mal kabule açık değil (tamamlandı, kapatıldı ya da iptal edildi). Kayıt yapılmadı.',
  fraction: 'Bir kalemde ondalık miktar var ama bu birim tam sayı istiyor. Kayıt yapılmadı.',
  keyReused: 'Bu işlem anahtarı başka bir kayıt için kullanılmış. Onay penceresini kapatıp yeniden açın.',
  busy: 'Sistem yoğun. Tekrar denemek güvenlidir; çift kayıt oluşmaz.',
  network: 'Bağlantı kurulamadı. Kayıt yapılmış olabilir; tekrar denemek güvenlidir.',
  forbidden: 'Mal kabul için yetkiniz yok.',
  precondition: 'Sayfayı yenileyin ve tekrar deneyin.',
};

export function describeReceiptFailure(error: unknown): ReceiptFailure {
  if (error instanceof ApiError && error.code === 'QUANTITY_EXCEEDS_ORDERED') return { tag: 'exceeds', message: COPY.exceeds!, fieldErrors: {}, sameKey: false };
  const f = describePoFailure(error, 'close');
  return { ...f, message: COPY[f.tag] ?? f.message };
}
