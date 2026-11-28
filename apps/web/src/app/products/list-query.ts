import { Injectable } from '@angular/core';
import { ParamMap, Params } from '@angular/router';
import { VariantSort } from '@yapi/shared-client';

export type ActiveFilter = 'all' | 'active' | 'inactive';

export const PAGE_SIZES = [10, 25, 50, 100] as const;
export const DEFAULT_PAGE_SIZE = 25;
export const DEFAULT_SORT: VariantSort = 'productFamilyName';

const SORTS: readonly VariantSort[] = [
  'variantId', '-variantId', 'sku', '-sku', 'productFamilyName', '-productFamilyName', 'salesPrice', '-salesPrice',
];
const MAX_INT = 2147483647;

/** URL query parameter names of the product list (Turkish, matching the UI labels). */
export const QP = {
  category: 'kategori',
  brand: 'marka',
  status: 'durum',
  sort: 'sirala',
  page: 'sayfa',
  pageSize: 'boyut',
} as const;

export interface ListQueryState {
  categoryId: number | undefined;
  brandId: number | undefined;
  activeFilter: ActiveFilter;
  sort: VariantSort;
  page: number;
  pageSize: number;
}

export const DEFAULT_LIST_STATE: ListQueryState = {
  categoryId: undefined,
  brandId: undefined,
  activeFilter: 'all',
  sort: DEFAULT_SORT,
  page: 1,
  pageSize: DEFAULT_PAGE_SIZE,
};

export function positiveInt(raw: string | null): number | undefined {
  if (raw === null || !/^\d{1,10}$/.test(raw)) {
    return undefined;
  }
  const n = Number(raw);
  return n >= 1 && n <= MAX_INT ? n : undefined;
}

/** Sanitises untrusted URL parameters; anything invalid falls back to the default. Never throws. */
export function parseListQuery(map: ParamMap): ListQueryState {
  const status = map.get(QP.status);
  const sort = map.get(QP.sort);
  const size = positiveInt(map.get(QP.pageSize));
  return {
    categoryId: positiveInt(map.get(QP.category)),
    brandId: positiveInt(map.get(QP.brand)),
    activeFilter: status === 'aktif' ? 'active' : status === 'pasif' ? 'inactive' : 'all',
    sort: sort !== null && (SORTS as readonly string[]).includes(sort) ? (sort as VariantSort) : DEFAULT_SORT,
    page: positiveInt(map.get(QP.page)) ?? 1,
    pageSize: size !== undefined && (PAGE_SIZES as readonly number[]).includes(size) ? size : DEFAULT_PAGE_SIZE,
  };
}

/** Canonical URL parameters: defaults are omitted so URLs stay short and stable. */
export function toQueryParams(state: ListQueryState): Params {
  const params: Params = {};
  if (state.categoryId !== undefined) params[QP.category] = String(state.categoryId);
  if (state.brandId !== undefined) params[QP.brand] = String(state.brandId);
  if (state.activeFilter !== 'all') params[QP.status] = state.activeFilter === 'active' ? 'aktif' : 'pasif';
  if (state.sort !== DEFAULT_SORT) params[QP.sort] = state.sort;
  if (state.page !== 1) params[QP.page] = String(state.page);
  if (state.pageSize !== DEFAULT_PAGE_SIZE) params[QP.pageSize] = String(state.pageSize);
  return params;
}

/** True when the raw URL already equals the canonical form for its sanitised state (known parameters only). */
export function isCanonical(map: ParamMap, state: ListQueryState): boolean {
  const canonical = toQueryParams(state);
  return Object.values(QP).every((name) => {
    const all = map.getAll(name);
    const expected = canonical[name] as string | undefined;
    return expected === undefined ? all.length === 0 : all.length === 1 && all[0] === expected;
  });
}

export function stateKey(state: ListQueryState): string {
  return JSON.stringify(state);
}

/** In-memory (session) memory of the last list view so the detail page can link back to the same context. */
@Injectable({ providedIn: 'root' })
export class ProductListContext {
  params: Params = {};
}
