import { toMillis } from '../core/quantity';

const MONEY = /^(\d+)(?:\.(\d+))?$/;

/** Display-only line total in hundredths (price x quantity, rounded half up); exact BigInt, never floats. null when not canonical. */
export function lineCents(price: string, quantity: string): bigint | null {
  const m = MONEY.exec(price.trim());
  const q = toMillis(quantity);
  if (!m || q === null || q < 0n) return null;
  const micros = BigInt(m[1] + (m[2] ?? '').padEnd(6, '0').slice(0, 6)); // shortcut: prices beyond 6 decimals are truncated
  return (micros * q + 5_000_000n) / 10_000_000n;
}

export function centsToMoney(cents: bigint): string {
  const d = cents.toString().padStart(3, '0');
  return `${d.slice(0, -2)}.${d.slice(-2)}`;
}

/** Estimated total of lines as a canonical money string; lines that cannot be priced count as 0. */
export function estimatedTotal(lines: readonly { unitPrice: string; quantity: string }[]): string {
  return centsToMoney(lines.reduce((sum, l) => sum + (lineCents(l.unitPrice, l.quantity) ?? 0n), 0n));
}

/** Typed quantity to canonical "2.500" (comma or dot), or null when not > 0, over 3 decimals, or fractional on an integral unit. */
export function parseQuantity(text: string, allowsFractions: boolean): string | null {
  const m = /^(\d{1,9})(?:[.,](\d{1,3}))?$/.exec(text.trim());
  if (!m) return null;
  const frac = (m[2] ?? '').padEnd(3, '0');
  if (!allowsFractions && /[1-9]/.test(frac)) return null;
  const canonical = `${m[1]}.${frac}`;
  return (toMillis(canonical) ?? 0n) > 0n ? canonical : null;
}

/** The server names the first shortage only in `detail` ("... of variant 10042 ..."); best effort, null when absent. */
export function variantIdFromDetail(detail: string | undefined): number | null {
  const m = /variant (\d+)/i.exec(detail ?? '');
  return m ? Number(m[1]) : null;
}
