import { ParamMap } from '@angular/router';
import { SalesQuery } from '@yapi/shared-client';
import { addDays, dayDiff } from '../core/format';

/** URL carries inclusive store dates (same as /raporlar); the API takes an exclusive `to`. */
export interface SalesRange { from: string | undefined; to: string | undefined }

const ok = (v: string | null): string | undefined => (v !== null && dayDiff(v, v) !== null ? v : undefined);

/** Untrusted URL to range; junk or an end before the start is dropped. */
export function parseSalesRange(map: ParamMap): SalesRange {
  const from = ok(map.get('from'));
  let to = ok(map.get('to'));
  if (from && to && to < from) to = undefined;
  return { from, to };
}

export const salesRangeQuery = (r: SalesRange): Pick<SalesQuery, 'from' | 'to'> => ({
  ...(r.from ? { from: r.from } : {}),
  ...(r.to ? { to: addDays(r.to, 1) } : {}),
});
