/** Quantity text entry for opening-balance cells (string rules only, never parseFloat/Number). The backend stays authoritative. */
export interface QuantityUnit {
  name: string;
  allowsFractionalQuantity: boolean;
}

export type QuantityParse =
  | { kind: 'empty' }
  | { kind: 'ok'; canonical: string }
  | { kind: 'error'; message: string };

export const MAX_QUANTITY_DIGITS = 9;

const err = (message: string): QuantityParse => ({ kind: 'error', message });

/**
 * Parses what the user typed. Comma is the decimal separator. A dot followed by exactly three digits is ambiguous
 * (thousands or decimal) and rejected. Zero is rejected ("leave it empty"). Integral units reject any separator.
 * Canonical output has no leading zeros and exactly three decimals ("35.500").
 */
export function parseQuantityInput(raw: string, unit: QuantityUnit): QuantityParse {
  const text = raw.trim();
  if (text === '') {
    return { kind: 'empty' };
  }
  if (/^\d+\.\d{3}$/.test(text)) {
    return err(
      unit.allowsFractionalQuantity
        ? 'Nokta binlik ayırıcı mı, ondalık mı? 1200 ya da 1,2 yazın.'
        : 'Tam sayı girin, nokta kullanmayın: 1200.',
    );
  }
  const match = /^(\d+)(?:[.,](\d{1,3}))?$/.exec(text);
  if (!match) {
    return err(/^\d+[.,]\d{4,}$/.test(text) ? 'En çok 3 ondalık basamak girilebilir.' : 'Geçerli bir miktar girin (örn. 12 ya da 12,5).');
  }
  const integer = match[1].replace(/^0+(?=\d)/, '');
  const fraction = match[2];
  if (integer.length > MAX_QUANTITY_DIGITS) {
    return err('En çok 999.999.999,999 girilebilir.');
  }
  if (/^0*$/.test(integer + (fraction ?? ''))) {
    return err('Sıfırdan büyük girin; yoksa boş bırakın.');
  }
  if (fraction !== undefined && !unit.allowsFractionalQuantity) {
    return err(`${unit.name} kesirli olamaz. Tam sayı girin.`);
  }
  return { kind: 'ok', canonical: `${integer}.${(fraction ?? '').padEnd(3, '0')}` };
}

/** Canonical "35.500" to editable text "35,5" (no grouping, trailing zeros trimmed, comma decimal). */
export function canonicalToInput(canonical: string): string {
  const match = /^(\d+)(?:\.(\d{1,3}))?$/.exec(canonical.trim());
  if (!match) {
    return canonical;
  }
  const fraction = (match[2] ?? '').replace(/0+$/, '');
  return fraction ? `${match[1].replace(/^0+(?=\d)/, '')},${fraction}` : match[1].replace(/^0+(?=\d)/, '');
}
