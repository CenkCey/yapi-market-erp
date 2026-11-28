import type { IconName } from '../shared/icon';

export const OPEN_STATUSES = ['CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED'] as const;
const STATUS_TEXT: Record<string, string> = {
  CREATED: 'Düzenlenebilir',
  PREPARING: 'Hazırlanıyor',
  ON_HOLD: 'Beklemede',
  PARTIALLY_SHIPPED: 'Kısmen gönderildi',
  SHIPPED: 'Yolda',
  COMPLETED: 'Tamamlandı',
  CANCELLED: 'İptal edildi',
};
export const statusText = (s: string): string => STATUS_TEXT[s] ?? s;
/** Status chip tone and icon (text always shown too, never colour alone). */
const STATUS_TONE: Record<string, [string, IconName]> = {
  CREATED: ['info', 'pencil'], PREPARING: ['off', 'lock'], ON_HOLD: ['warn', 'pause'], PARTIALLY_SHIPPED: ['ok', 'truck'], SHIPPED: ['ok', 'truck'], COMPLETED: ['ok', 'check'], CANCELLED: ['off', 'x'],
};
export const statusTone = (s: string): [string, IconName] => STATUS_TONE[s] ?? ['off', 'info'];

/**
 * Canonical quantity ("12.500") from input. Only digits plus a comma decimal are accepted: a dot is rejected because
 * the display uses it as thousands separator ("1.000" would be ambiguous). Null when not positive or > 3 decimals.
 */
export function parseQuantityInput(raw: string, allowZero = false): string | null {
  const m = /^(\d{1,9})(?:,(\d{1,3}))?$/.exec(raw.trim());
  if (!m) return null;
  const q = `${Number(m[1])}.${(m[2] ?? '').padEnd(3, '0')}`;
  return q === '0.000' && !allowZero ? null : q;
}

/** Canonical quantity back to input text with no thousands separator ("1000.000" -> "1000", "12.500" -> "12,5"); round-trips with parseQuantityInput. */
export function toInput(q: string): string {
  const [i, f = ''] = q.split('.');
  const frac = f.replace(/0+$/, '');
  return frac ? `${i},${frac}` : i;
}

/** Signed difference "+5" / "-2,5" between two canonical quantities (null when unparseable or equal). */
export function deltaText(next: string, prev: string): string | null {
  const ms = (q: string) => { const [i, f = ''] = q.split('.'); return Number(i) * 1000 + Number(f.padEnd(3, '0').slice(0, 3)); };
  const d = ms(next) - ms(prev);
  return d === 0 || Number.isNaN(d) ? null : `${d > 0 ? '+' : '-'}${toInput(`${Math.floor(Math.abs(d) / 1000)}.${String(Math.abs(d) % 1000).padStart(3, '0')}`)}`;
}
