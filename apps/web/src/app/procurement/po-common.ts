import { ApiError, PurchaseOrderLine, PurchaseOrderSort } from '@yapi/shared-client';
import { describeFailure } from '../core/error-messages';
import { dayDiff } from '../core/format';
import { toMillis } from '../core/quantity';

export const PO_PAGE_SIZE = 25;
export const REASON_MAX = 500;
export const MAX_ORDER_LINES = 100;

export type PoPreset = 'acik' | 'tamamlanan' | 'kapatilan' | 'tumu';
export const PO_PRESETS: [PoPreset, string][] = [['acik', 'Açık'], ['tamamlanan', 'Tamamlanan'], ['kapatilan', 'Kapatılan'], ['tumu', 'Tümü']];
export const PO_PRESET_STATUS: Record<PoPreset, ('SUBMITTED' | 'PARTIALLY_RECEIVED' | 'COMPLETED' | 'CLOSED_SHORT' | 'CANCELLED')[] | undefined> = {
  acik: ['SUBMITTED', 'PARTIALLY_RECEIVED'], tamamlanan: ['COMPLETED'], kapatilan: ['CLOSED_SHORT', 'CANCELLED'], tumu: undefined,
};
export const PO_SORT_PARAMS: Record<string, PurchaseOrderSort> = { yeni: '-createdAt', eski: 'createdAt', no: '-purchaseOrderId', durum: 'status' };
export const PO_SORT_LABELS: [string, string][] = [['yeni', 'En yeni'], ['eski', 'En eski'], ['no', 'Sipariş no'], ['durum', 'Duruma göre']];

export const PO_STATUS_VIEW: Record<string, { label: string; cls: string }> = {
  SUBMITTED: { label: 'Gönderildi', cls: 'badge-info' },
  PARTIALLY_RECEIVED: { label: 'Kısmen teslim alındı', cls: 'badge-warn' },
  COMPLETED: { label: 'Tamamlandı', cls: 'badge-ok' },
  CLOSED_SHORT: { label: 'Eksik kapatıldı', cls: 'badge-off' },
  CANCELLED: { label: 'İptal edildi', cls: 'badge-off' },
};
export const poStatusView = (s: string): { label: string; cls: string } => PO_STATUS_VIEW[s] ?? { label: s, cls: 'badge-off' };
export const isOpenPo = (s: string): boolean => s === 'SUBMITTED' || s === 'PARTIALLY_RECEIVED';

export const CLOSE_PRESETS = ['Tedarikçi teslim edemiyor', 'Ürün artık gerekmiyor', 'Yanlış sipariş', 'Fiyat/koşul anlaşılamadı'];

/** Explanation only; the server decides the real outcome. */
export function closeOutcome(lines: PurchaseOrderLine[]): 'cancelled' | 'short' {
  return lines.every((l) => (toMillis(l.receivedQuantity) ?? 0n) === 0n) ? 'cancelled' : 'short';
}

/** Whole-percent widths for the line bar (display only; numbers are always shown beside it). */
export function lineBar(l: Pick<PurchaseOrderLine, 'orderedQuantity' | 'receivedQuantity' | 'closedQuantity'>): { received: number; closed: number } {
  const o = toMillis(l.orderedQuantity) ?? 0n;
  if (o <= 0n) return { received: 0, closed: 0 };
  const pct = (v: bigint | null) => (v === null || v <= 0n ? 0 : Math.min(100, Number((v * 100n) / o)));
  const received = pct(toMillis(l.receivedQuantity));
  return { received, closed: Math.min(100 - received, pct(toMillis(l.closedQuantity))) };
}

/** Totals only when all lines share one unit (never sum across units). */
export function poTotals(lines: PurchaseOrderLine[]): { unit: string; ordered: string; received: string; closed: string; open: string } | null {
  if (lines.length === 0 || new Set(lines.map((l) => l.unit.unitId)).size !== 1) return null;
  const sum = (k: 'orderedQuantity' | 'receivedQuantity' | 'closedQuantity' | 'openQuantity') => lines.reduce((a, l) => a + (toMillis(l[k]) ?? 0n), 0n);
  const text = (v: bigint) => { const d = v.toString().padStart(4, '0'); return `${d.slice(0, -3)}.${d.slice(-3)}`; };
  return { unit: lines[0].unit.name, ordered: text(sum('orderedQuantity')), received: text(sum('receivedQuantity')), closed: text(sum('closedQuantity')), open: text(sum('openQuantity')) };
}

export type PoTag = 'stale' | 'invalidState' | 'variantInactive' | 'fraction' | 'notMapped' | 'supplierInactive' | 'keyReused' | 'busy' | 'network' | 'validation' | 'forbidden' | 'csrf' | 'notFound' | 'precondition' | 'other';
export interface PoFailure { tag: PoTag; message: string; fieldErrors: Record<string, string[]>; sameKey: boolean }

const CODE_TAG: Record<string, [PoTag, string]> = {
  STALE_VERSION: ['stale', ''],
  INVALID_STATE_TRANSITION: ['invalidState', ''],
  VARIANT_INACTIVE: ['variantInactive', 'Pasif bir ürün sipariş kalemi olamaz. Bu talep beklemede kalır; ürünü kontrol edin.'],
  FRACTION_NOT_ALLOWED: ['fraction', 'Bu birim ondalık miktar kabul etmiyor. Tam sayı girin.'],
  SUPPLIER_NOT_MAPPED: ['notMapped', 'Seçili tedarikçi bu ürünlerden birine bağlı değil (bağlantı az önce değişmiş olabilir). Sipariş oluşturulmadı.'],
  SUPPLIER_INACTIVE: ['supplierInactive', 'Bu tedarikçi pasif. Başka tedarikçili talepleri seçin ya da tedarikçiyi etkinleştirin.'],
  IDEMPOTENCY_KEY_REUSED: ['keyReused', 'Bu işlem anahtarı başka bir işlem için kullanılmış. Pencereyi kapatıp yeniden açın.'],
  CSRF_TOKEN_INVALID: ['csrf', 'Oturum doğrulanamadı. Sayfayı yenileyin.'],
  PRECONDITION_REQUIRED: ['precondition', 'Sayfayı yenileyin.'],
};

/** Error table of W12 4.3 / 7.3. `sameKey`: a retry of the identical body is safe with the same idempotency key. */
export function describePoFailure(error: unknown, action: 'create' | 'close' | 'shipment'): PoFailure {
  const f = describeFailure(error);
  const code = (error instanceof ApiError ? error.code : '') ?? '';
  const hit = CODE_TAG[code];
  const done = action === 'create' ? 'Sipariş oluşturulmadı.' : action === 'shipment' ? 'Sevkiyat bilgisi kaydedilmedi.' : 'Kapatma yapılmadı.';
  if (hit) {
    const [tag, text] = hit;
    const message = tag === 'stale'
      ? (action === 'shipment' ? 'Sipariş siz bakarken değişti. Sevkiyat bilgisi kaydedilmedi.' : action === 'create' ? 'Seçtiğiniz taleplerden biri siz bakarken değişti (düzenlendi, reddedildi ya da başkası onayladı). Sipariş oluşturulmadı.' : 'Sipariş siz bakarken değişti. Kapatma yapılmadı.')
      : tag === 'invalidState'
        ? (action === 'shipment' ? 'Sipariş artık açık değil (kapatılmış ya da tamamlanmış). Sevkiyat bilgisi değiştirilemez.' : action === 'create' ? 'Bir talep artık beklemede değil (siparişe dönüşmüş ya da reddedilmiş). Sipariş oluşturulmadı.' : 'Sipariş zaten kapatılmış ya da tamamlanmış.')
        : text;
    return { tag, message, fieldErrors: f.fieldErrors, sameKey: false };
  }
  if (f.kind === 'busy') return { tag: 'busy', message: action === 'shipment' ? 'Sistem yoğun ya da bağlantı kesildi. Kayıt uygulanmış olabilir; güncel hali yükleyip kontrol edin.' : action === 'create' ? 'Sistem yoğun. Aynı işlem tekrar denenebilir; çift sipariş oluşmaz.' : 'Sistem yoğun. Kapatma uygulanmış olabilir; tekrar denemek güvenlidir.', fieldErrors: {}, sameKey: true };
  if (f.kind === 'network' || f.kind === 'other') return { tag: f.kind === 'network' ? 'network' : 'other', message: action === 'shipment' ? 'Sistem yoğun ya da bağlantı kesildi. Kayıt uygulanmış olabilir; güncel hali yükleyip kontrol edin.' : action === 'create' ? 'Bağlantı kurulamadı. Sipariş oluşturulmuş olabilir; tekrar denemek güvenlidir.' : 'Bağlantı kurulamadı. Kapatma uygulanmış olabilir; tekrar denemek güvenlidir.', fieldErrors: {}, sameKey: true };
  if (f.kind === 'forbidden') return { tag: 'forbidden', message: action === 'shipment' ? 'Sevkiyat bilgisini yalnızca satın alma yetkisi olanlar değiştirebilir.' : action === 'create' ? 'Bu işlem için yetkiniz yok.' : 'Siparişi yalnızca yönetici kapatabilir.', fieldErrors: {}, sameKey: false };
  if (f.kind === 'notFound') return { tag: 'notFound', message: 'Bu sipariş bulunamadı.', fieldErrors: {}, sameKey: false };
  if (f.kind === 'validation') return { tag: 'validation', message: f.message, fieldErrors: f.fieldErrors, sameKey: false };
  return { tag: 'other', message: `${f.message} ${done}`, fieldErrors: {}, sameKey: false };
}

export const SHIPMENT_VIEW: Record<string, { label: string; cls: string }> = {
  AWAITING_SHIPMENT: { label: 'Sevk bekleniyor', cls: 'badge-off' },
  IN_TRANSIT: { label: 'Yolda', cls: 'badge-info' },
};
export const shipmentView = (s: string): { label: string; cls: string } => SHIPMENT_VIEW[s] ?? { label: s, cls: 'badge-off' };

/** Display-only date hint: late / today, only for open orders with a date. */
export function shipmentTiming(status: string, date: string | null, today: string): { kind: 'late' | 'today' | 'none'; days: number } {
  const d = date && isOpenPo(status) ? dayDiff(date, today) : null;
  if (d === null) return { kind: 'none', days: 0 };
  return d > 0 ? { kind: 'late', days: d } : d === 0 ? { kind: 'today', days: 0 } : { kind: 'none', days: 0 };
}

/** UX precheck only (server decides): real calendar date within one year of the store day. */
export function shipmentDateError(value: string, today: string): string | null {
  if (!value) return null;
  const d = dayDiff(today, value);
  if (d === null) return 'Geçerli bir tarih girin.';
  return Math.abs(d) > 366 ? 'Tarih bugünden en fazla bir yıl önce ya da sonra olabilir.' : null;
}
