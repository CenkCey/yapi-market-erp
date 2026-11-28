import { Component, computed, input } from '@angular/core';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';

export const HOLD_PRESETS = ['Depo sayımı yapılıyor', 'Stok yetersiz, tedarik bekleniyor', 'Ürün bulunamadı'];
export const OPEN_STATUSES = ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'] as const;
export const QUEUE_STATUSES = ['CREATED', 'ON_HOLD', 'PREPARING', 'PARTIALLY_SHIPPED'] as const;
export const SHIPMENT_STATUS: Record<string, { label: string; cls: string }> = {
  IN_TRANSIT: { label: 'Yolda', cls: 'badge-info' },
  RECEIVED: { label: 'Teslim alındı', cls: 'badge-ok' },
  DISCREPANCY: { label: 'Fark var', cls: 'badge-warn' },
  RESOLVED: { label: 'Çözüldü', cls: 'badge-off' },
};
export const shipStatusView = (s: string): { label: string; cls: string } => SHIPMENT_STATUS[s] ?? { label: s, cls: 'badge-off' };

export interface Notice { cls: 'alert-error' | 'alert-warn' | 'alert-info' | 'alert-ok'; text: string; stockLink?: boolean }

/** Receive precheck (W10 4.3): like ship, but 0 is valid and the maximum is the shipped quantity. UX only. */
export function parseReceiveQuantity(text: string, allowsFractions: boolean, shippedMillis: bigint, unit: string): { value: string | null; error: string | null } {
  const t = text.trim();
  if (!t) return { value: null, error: 'Sayılan miktarı yazın.' };
  if (t.startsWith('-')) return { value: null, error: 'Miktar negatif olamaz.' };
  const m = /^(\d+)(?:[.,](\d*))?$/.exec(t);
  if (!m) return { value: null, error: 'Geçerli bir miktar yazın.' };
  const frac = m[2] ?? '';
  if (frac.length > 3) return { value: null, error: 'En çok 3 ondalık girilebilir.' };
  if (!allowsFractions && /[1-9]/.test(frac)) return { value: null, error: 'Bu birimde ondalık miktar girilemez.' };
  const whole = m[1].replace(/^0+(?=\d)/, '');
  const value = `${whole}.${frac.padEnd(3, '0')}`;
  const millis = toMillis(value);
  if (whole.length > 9 || (millis !== null && millis > shippedMillis)) {
    return { value: null, error: `Sevk edilenden fazla girilemez. En çok ${formatQuantity(millisToCanonical(shippedMillis))} ${unit}.` };
  }
  return { value, error: null };
}

/** Idempotency key attempt (W09 4.3): reuse only for the same action, ETag and body after an inconclusive try. */
export interface Attempt { action: string; etag: string; body: string; key: string }
export const newKey = (): string => crypto.randomUUID();
export function keyFor(prev: Attempt | null, action: string, etag: string, body: string): Attempt {
  return prev && prev.action === action && prev.etag === etag && prev.body === body ? prev : { action, etag, body, key: newKey() };
}

/** Ship precheck: the repl rules plus "not above reserved". UX only; the server decides. */
export function parseShipQuantity(text: string, allowsFractions: boolean, reservedMillis: bigint, unit: string): { value: string | null; error: string | null } {
  const p = parseReplQuantity(text, allowsFractions);
  if (p.value === null) return p;
  const m = toMillis(p.value);
  if (m !== null && m > reservedMillis) {
    return { value: null, error: `En çok ${formatQuantity(millisToCanonical(reservedMillis))} ${unit} sevk edilebilir.` };
  }
  return p;
}

export const MAX_REASON = 500;
export const REASON_PRESETS = ['Stok başka yoldan geldi', 'Yanlış tetiklendi', 'İhtiyaç kalmadı'];

const STATUS: Record<string, { label: string; cls: string }> = {
  CREATED: { label: 'Yeni', cls: 'badge-info' },
  PREPARING: { label: 'Hazırlanıyor', cls: 'badge-warn' },
  ON_HOLD: { label: 'Beklemede', cls: 'badge-warn' },
  PARTIALLY_SHIPPED: { label: 'Kısmen sevk edildi', cls: 'badge-warn' },
  SHIPPED: { label: 'Sevk edildi', cls: 'badge-info' },
  COMPLETED: { label: 'Tamamlandı', cls: 'badge-ok' },
  CANCELLED: { label: 'İptal edildi', cls: 'badge-off' },
};

export const TRIGGER_LABEL: Record<string, string> = {
  SALE: 'Satış',
  SALE_CANCEL: 'Satış iptali',
  COUNT_APPROVAL: 'Sayım onayı',
  OPENING: 'Açılış stoğu',
  POLICY_CHANGE: 'Stok politikası değişikliği',
  VARIANT_ACTIVATION: 'Varyant aktifleştirildi',
  RECEIPT: 'Teslim alma sonrası kontrol',
  REMAINDER_CANCEL: 'Kalan iptali sonrası kontrol',
  DISCREPANCY_RESOLUTION: 'Fark çözümü sonrası kontrol',
};

/** Status pill; text always present. Unknown status shows raw and neutral. */
@Component({
  selector: 'app-replenishment-status',
  template: `<span [class]="'badge ' + view().cls">@if (status() === 'ON_HOLD') {<svg class="hold-glyph" viewBox="0 0 6 8" aria-hidden="true"><path d="M0 0h2v8H0zM4 0h2v8H4z" /></svg>}{{ view().label }}</span>`,
})
export class ReplenishmentStatusComponent {
  readonly status = input.required<string>();
  protected readonly view = computed(() => STATUS[this.status()] ?? { label: this.status(), cls: 'badge-off' });
}

/** Shipment status chip; DISCREPANCY carries a warning triangle (aria-hidden), text always present. */
@Component({
  selector: 'app-shipment-status',
  template: `<span [class]="'badge ' + view().cls">@if (status() === 'DISCREPANCY') {<svg class="hold-glyph" viewBox="0 0 8 8" aria-hidden="true"><path d="M4 0l4 8H0z" /></svg>}{{ view().label }}</span>`,
})
export class ShipmentStatusComponent {
  readonly status = input.required<string>();
  protected readonly view = computed(() => shipStatusView(this.status()));
}

export function replStatusLabel(status: string): string {
  return STATUS[status]?.label ?? status;
}

export function triggerLabel(type: string): string {
  return TRIGGER_LABEL[type] ?? type;
}

/** Route and label of the source document; null route means plain text. UX only. */
export function triggerRef(type: string, id: number | null): { text: string; link: string[] | null } {
  if (id === null) return { text: 'Belge yok', link: null };
  if (type === 'SALE' || type === 'SALE_CANCEL') return { text: `Satış #${id}`, link: ['/satis', String(id)] };
  if (type === 'COUNT_APPROVAL') return { text: `Sayım #${id}`, link: ['/stok/sayim', String(id)] };
  if (type === 'RECEIPT' || type === 'DISCREPANCY_RESOLUTION') return { text: `Sevk #${id}`, link: null };
  if (type === 'REMAINDER_CANCEL') return { text: `Talep #${id}`, link: null };
  return { text: `Belge #${id}`, link: null };
}

/** Typed new quantity to canonical "2.500". UX precheck only; the server decides. */
export function parseReplQuantity(text: string, allowsFractions: boolean): { value: string | null; error: string | null } {
  const t = text.trim();
  if (!t) return { value: null, error: 'Miktarı yazın.' };
  const m = /^(\d+)(?:[.,](\d*))?$/.exec(t);
  if (!m) return { value: null, error: 'Geçerli bir miktar yazın.' };
  const frac = m[2] ?? '';
  if (frac.length > 3) return { value: null, error: 'En çok 3 ondalık girilebilir.' };
  if (!allowsFractions && /[1-9]/.test(frac)) return { value: null, error: 'Bu birimde ondalık miktar girilemez.' };
  const whole = m[1].replace(/^0+(?=\d)/, '');
  if (whole.length > 9) return { value: null, error: 'Miktar en çok 999.999.999,999 olabilir.' };
  const value = `${whole}.${frac.padEnd(3, '0')}`;
  if (!/[1-9]/.test(value)) return { value: null, error: 'Miktar sıfırdan büyük olmalı.' };
  return { value, error: null };
}
