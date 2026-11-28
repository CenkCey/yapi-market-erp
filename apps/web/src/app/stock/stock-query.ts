import { ParamMap, Params } from '@angular/router';
import { BelowMinimumKind, STOCK_BALANCE_SORTS, StockBalanceSort } from '@yapi/shared-client';
import { ActiveFilter, QP, positiveInt } from '../products/list-query';

export type StockView = 'summary' | 'detail';

export const STOCK_PAGE_SIZE = 25;
export const DEFAULT_STOCK_SORT: StockBalanceSort = 'variantId';
/** Same parameter names as the product list; the view switch is new. */
export const SQP = { ...QP, view: 'gorunum', below: 'belowMinimum' } as const;

export interface StockQueryState {
  categoryId: number | undefined;
  activeFilter: ActiveFilter;
  sort: StockBalanceSort;
  page: number;
  view: StockView;
  /** Dashboard critical-card link: only variants at or below the shelf / warehouse minimum (server decides). */
  belowMinimum: BelowMinimumKind | undefined;
}

export const DEFAULT_STOCK_STATE: StockQueryState = {
  categoryId: undefined,
  activeFilter: 'all',
  sort: DEFAULT_STOCK_SORT,
  page: 1,
  view: 'summary',
  belowMinimum: undefined,
};

/** Sanitises untrusted URL parameters; anything invalid falls back to the default. Never throws. */
export function parseStockQuery(map: ParamMap): StockQueryState {
  const status = map.get(SQP.status);
  const sort = map.get(SQP.sort);
  return {
    categoryId: positiveInt(map.get(SQP.category)),
    activeFilter: status === 'aktif' ? 'active' : status === 'pasif' ? 'inactive' : 'all',
    sort: sort !== null && (STOCK_BALANCE_SORTS as readonly string[]).includes(sort) ? (sort as StockBalanceSort) : DEFAULT_STOCK_SORT,
    page: positiveInt(map.get(SQP.page)) ?? 1,
    view: map.get(SQP.view) === 'ayrintili' ? 'detail' : 'summary',
    belowMinimum: map.get(SQP.below) === 'shelf' || map.get(SQP.below) === 'warehouse' ? (map.get(SQP.below) as BelowMinimumKind) : undefined,
  };
}

/** Canonical URL parameters: defaults are omitted. */
export function toStockParams(state: StockQueryState): Params {
  const params: Params = {};
  if (state.categoryId !== undefined) params[SQP.category] = String(state.categoryId);
  if (state.activeFilter !== 'all') params[SQP.status] = state.activeFilter === 'active' ? 'aktif' : 'pasif';
  if (state.sort !== DEFAULT_STOCK_SORT) params[SQP.sort] = state.sort;
  if (state.page !== 1) params[SQP.page] = String(state.page);
  if (state.view === 'detail') params[SQP.view] = 'ayrintili';
  if (state.belowMinimum) params[SQP.below] = state.belowMinimum;
  return params;
}

/** True when the raw URL already equals the canonical form (the stock page's own parameters only). */
export function isCanonicalStock(map: ParamMap, state: StockQueryState): boolean {
  const canonical = toStockParams(state);
  return [SQP.category, SQP.status, SQP.sort, SQP.page, SQP.view, SQP.below].every((name) => {
    const all = map.getAll(name);
    const expected = canonical[name] as string | undefined;
    return expected === undefined ? all.length === 0 : all.length === 1 && all[0] === expected;
  });
}
