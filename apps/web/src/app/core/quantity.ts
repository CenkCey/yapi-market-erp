const CANONICAL = /^(-?)(\d+)(?:\.(\d{1,3}))?$/;

/**
 * Canonical Quantity string ("84.500") to Turkish display ("84,5"): thousands grouped with ".", comma decimal,
 * trailing zeros trimmed, whole values without fraction. String operations only. A non-zero fraction on an
 * integral unit is shown anyway (never hide data). Anything that is not canonical is returned unchanged.
 */
export function formatQuantity(quantity: string): string {
  const match = CANONICAL.exec(quantity.trim());
  if (!match) {
    return quantity;
  }
  const [, sign, integerRaw, fractionRaw = ''] = match;
  const integer = integerRaw.replace(/^0+(?=\d)/, '').replace(/\B(?=(\d{3})+(?!\d))/g, '.');
  const fraction = fractionRaw.replace(/0+$/, '');
  const negative = sign === '-' && (integer !== '0' || fraction !== '') ? '-' : '';
  return `${negative}${integer}${fraction ? ',' + fraction : ''}`;
}

/** True when the canonical string is exactly zero ("0", "0.000"); unparseable input counts as not zero. */
export function isZeroQuantity(quantity: string): boolean {
  const millis = toMillis(quantity);
  return millis !== null && millis === 0n;
}

/** Thousandths as BigInt (exact, no floats); null when not canonical. */
export function toMillis(quantity: string): bigint | null {
  const match = CANONICAL.exec(quantity.trim());
  if (!match) {
    return null;
  }
  const value = BigInt(match[2] + (match[3] ?? '').padEnd(3, '0'));
  return match[1] === '-' ? -value : value;
}

export interface LocationShare {
  /** Whole percentages of the total for the bar segments and captions (display only; the server owns the quantities). */
  shelf: number;
  warehouse: number;
  transit: number;
  /** `none`: total is zero; `no-shelf`: total above zero but nothing on the shelf area. */
  kind: 'none' | 'no-shelf' | 'split';
}

/**
 * Share of the total in whole percent for the split bar. Exact integer arithmetic on thousandths, rounded half up.
 * A non-zero part is never shown as 0 and a part below the total is never shown as 100.
 */
export function locationShare(shelf: string, warehouse: string, transit: string, total: string): LocationShare {
  const t = toMillis(total);
  const parts = [toMillis(shelf) ?? 0n, toMillis(warehouse) ?? 0n, toMillis(transit) ?? 0n];
  if (t === null || t <= 0n) {
    return { shelf: 0, warehouse: 0, transit: 0, kind: 'none' };
  }
  const pct = parts.map((p) => {
    if (p <= 0n) return 0;
    const rounded = Number((p * 100n * 2n + t) / (t * 2n));
    return p < t ? Math.min(99, Math.max(1, rounded)) : 100;
  });
  return { shelf: pct[0], warehouse: pct[1], transit: pct[2], kind: parts[0] <= 0n ? 'no-shelf' : 'split' };
}

/** Thousandths (non-negative) back to a canonical string (35500n -> "35.500"). */
export function millisToCanonical(millis: bigint): string {
  const digits = millis.toString().padStart(4, '0');
  return `${digits.slice(0, -3)}.${digits.slice(-3)}`;
}
