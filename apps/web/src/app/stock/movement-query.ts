import { ParamMap, Params } from '@angular/router';
import { MOVEMENT_TYPES, STOCK_LOCATION_CODES, StockMovementsQuery, VariantId, parseVariantId } from '@yapi/shared-client';

export const MOVEMENT_PAGE_SIZE = 25;
export const MQP = { variant: 'varyant', location: 'konum', type: 'tur' } as const;

type KnownLocation = (typeof STOCK_LOCATION_CODES)[number];
type KnownType = (typeof MOVEMENT_TYPES)[number];

export interface MovementQueryState {
  variantId: VariantId | undefined;
  location: KnownLocation | undefined;
  movementType: KnownType | undefined;
}

/** Sanitises untrusted URL parameters; anything invalid falls back to "no filter". Never throws. */
export function parseMovementQuery(map: ParamMap): MovementQueryState {
  const location = map.get(MQP.location);
  const type = map.get(MQP.type);
  return {
    variantId: parseVariantId(map.get(MQP.variant) ?? '') ?? undefined,
    location: (STOCK_LOCATION_CODES as readonly string[]).includes(location ?? '') ? (location as KnownLocation) : undefined,
    movementType: (MOVEMENT_TYPES as readonly string[]).includes(type ?? '') ? (type as KnownType) : undefined,
  };
}

export function toMovementParams(state: MovementQueryState): Params {
  const params: Params = {};
  if (state.variantId !== undefined) params[MQP.variant] = String(state.variantId);
  if (state.location) params[MQP.location] = state.location;
  if (state.movementType) params[MQP.type] = state.movementType;
  return params;
}

export function isCanonicalMovement(map: ParamMap, state: MovementQueryState): boolean {
  const canonical = toMovementParams(state);
  return Object.values(MQP).every((name) => {
    const all = map.getAll(name);
    const expected = canonical[name] as string | undefined;
    return expected === undefined ? all.length === 0 : all.length === 1 && all[0] === expected;
  });
}

export function toMovementsQuery(state: MovementQueryState, cursor?: string): StockMovementsQuery {
  return {
    pageSize: MOVEMENT_PAGE_SIZE,
    cursor,
    variantId: state.variantId,
    location: state.location,
    movementType: state.movementType,
  };
}
