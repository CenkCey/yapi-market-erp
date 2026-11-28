const MAX_VARIANT_ID = 2147483647;

/**
 * Client-side UX check mirroring the contract's lexical rule for `variantId` (the backend stays authoritative):
 * ASCII digits only, leading zeros accepted, value 1..2147483647. Surrounding whitespace is trimmed here for
 * typing convenience only; it is never sent. Returns null when the input must not be sent to the API.
 */
export function parseVariantId(input: string): number | null {
  const text = input.trim();
  if (!/^[0-9]+$/.test(text)) {
    return null;
  }
  const value = Number(text);
  return Number.isSafeInteger(value) && value >= 1 && value <= MAX_VARIANT_ID ? value : null;
}
