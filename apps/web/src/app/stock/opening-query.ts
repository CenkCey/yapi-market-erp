import { ParamMap, Params } from '@angular/router';
import { OPENING_BALANCE_SORTS, OPENING_BALANCE_STATUSES, OpeningBalanceSort } from '@yapi/shared-client';
import { QP, positiveInt } from '../products/list-query';

export type OpeningStatusFilter = (typeof OPENING_BALANCE_STATUSES)[number] | 'all';

export const OPENING_PAGE_SIZE = 25;
export const DEFAULT_OPENING_SORT: OpeningBalanceSort = '-createdAt';

/** Same parameter names as the other lists; status values are Turkish words. */
const STATUS_PARAM: Record<(typeof OPENING_BALANCE_STATUSES)[number], string> = { DRAFT: 'taslak', POSTED: 'kesinlesti', CANCELLED: 'iptal' };

export interface OpeningQueryState {
  status: OpeningStatusFilter;
  sort: OpeningBalanceSort;
  page: number;
}

export const DEFAULT_OPENING_STATE: OpeningQueryState = { status: 'all', sort: DEFAULT_OPENING_SORT, page: 1 };

/** Sanitises untrusted URL parameters; anything invalid falls back to the default. Never throws. */
export function parseOpeningQuery(map: ParamMap): OpeningQueryState {
  const status = map.get(QP.status);
  const sort = map.get(QP.sort);
  return {
    status: OPENING_BALANCE_STATUSES.find((s) => STATUS_PARAM[s] === status) ?? 'all',
    sort: sort !== null && (OPENING_BALANCE_SORTS as readonly string[]).includes(sort) ? (sort as OpeningBalanceSort) : DEFAULT_OPENING_SORT,
    page: positiveInt(map.get(QP.page)) ?? 1,
  };
}

/** Canonical URL parameters: defaults are omitted. */
export function toOpeningParams(state: OpeningQueryState): Params {
  const params: Params = {};
  if (state.status !== 'all') params[QP.status] = STATUS_PARAM[state.status];
  if (state.sort !== DEFAULT_OPENING_SORT) params[QP.sort] = state.sort;
  if (state.page !== 1) params[QP.page] = String(state.page);
  return params;
}

/** True when the raw URL already equals the canonical form (this page's own parameters only). */
export function isCanonicalOpening(map: ParamMap, state: OpeningQueryState): boolean {
  const canonical = toOpeningParams(state);
  return [QP.status, QP.sort, QP.page].every((name) => {
    const all = map.getAll(name);
    const expected = canonical[name] as string | undefined;
    return expected === undefined ? all.length === 0 : all.length === 1 && all[0] === expected;
  });
}
