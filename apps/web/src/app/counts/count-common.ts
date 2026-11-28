import { Component, computed, input } from '@angular/core';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';

export const COUNT_LOCATION_LABEL: Record<string, string> = { SHELF_AREA: 'Raf alanı', WAREHOUSE: 'Depo' };
export const COUNT_REASON_LABEL: Record<string, string> = { COUNT: 'Rutin sayım', DAMAGE: 'Hasar', LOSS: 'Kayıp', ENTRY_ERROR: 'Giriş hatası', OTHER: 'Diğer' };
export const MAX_COUNT_LINES = 100;
export const MAX_NOTE = 500;

const STATUS: Record<string, { label: string; cls: string }> = {
  SUBMITTED: { label: 'Onay bekliyor', cls: 'badge-warn' },
  APPROVED: { label: 'Onaylandı', cls: 'badge-ok' },
  REJECTED: { label: 'Reddedildi', cls: 'badge-err' },
  CANCELLED: { label: 'İptal edildi', cls: 'badge-off' },
};

/** Status pill; text always present. Unknown status shows raw and neutral. */
@Component({ selector: 'app-count-status', template: `<span [class]="'badge ' + view().cls">{{ view().label }}</span>` })
export class CountStatusBadgeComponent {
  readonly status = input.required<string>();
  protected readonly view = computed(() => STATUS[this.status()] ?? { label: this.status(), cls: 'badge-off' });
}

export function statusLabel(status: string): string {
  return STATUS[status]?.label ?? status;
}

/** Typed counted quantity to canonical "2.500". Unlike sales, 0 is valid and empty is an error. UX precheck only. */
export function parseCountQuantity(text: string, allowsFractions: boolean): { value: string | null; error: string | null } {
  const t = text.trim();
  if (!t) return { value: null, error: 'Sayılan miktarı yazın.' };
  const m = /^(\d{1,9})(?:[.,](\d+))?$/.exec(t);
  if (!m) return { value: null, error: 'Miktar sıfır veya daha büyük olmalı.' };
  const frac = m[2] ?? '';
  if (frac.length > 3) return { value: null, error: 'En çok 3 ondalık girilebilir.' };
  if (!allowsFractions && /[1-9]/.test(frac)) return { value: null, error: 'Bu birimde ondalık miktar girilemez.' };
  return { value: `${m[1]}.${frac.padEnd(3, '0')}`, error: null };
}

export interface DiffView {
  dir: 'up' | 'down' | 'eq';
  text: string;
}

/** Display-only difference (counted - system); the server posts the same arithmetic. */
export function diffView(counted: string, system: string): DiffView {
  const d = (toMillis(counted) ?? 0n) - (toMillis(system) ?? 0n);
  if (d === 0n) return { dir: 'eq', text: '0' };
  const abs = formatQuantity(millisToCanonical(d < 0n ? -d : d));
  return d > 0n ? { dir: 'up', text: '+' + abs } : { dir: 'down', text: '−' + abs };
}

export function countSummary(lines: readonly { countedQuantity: string; systemQuantity: string }[]): { up: number; down: number; eq: number } {
  const r = { up: 0, down: 0, eq: 0 };
  for (const l of lines) r[diffView(l.countedQuantity, l.systemQuantity).dir]++;
  return r;
}
