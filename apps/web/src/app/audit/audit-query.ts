import { ParamMap, Params } from '@angular/router';
import { AuditEventsQuery } from '@yapi/shared-client';
import { ENTITY_TYPES, isCalendarDate, istanbulMidnightUtc } from './audit-format';
import { EVENT_INFO } from './audit-format';
import { USER_ID_RE } from '../users/user-common';

export const AUDIT_PAGE_SIZE = 25;
export const AQP = { types: 'tur', entity: 'varlik', actor: 'yapan', from: 'baslangic', to: 'bitis' } as const;

export interface AuditFilter {
  eventTypes: string[];
  entityType: string | undefined;
  entityId: string | undefined;
  actorUserId: string | undefined;
  from: string | undefined;
  to: string | undefined;
}
export const EMPTY_FILTER: AuditFilter = { eventTypes: [], entityType: undefined, entityId: undefined, actorUserId: undefined, from: undefined, to: undefined };

export const ENTITY_ID_RE = /^[A-Za-z0-9._-]{1,64}$/;

/** Untrusted URL to filter; invalid parts are dropped and reported. Never throws. */
export function parseAuditQuery(map: ParamMap): { filter: AuditFilter; invalid: boolean } {
  let invalid = false;
  const known = Object.keys(EVENT_INFO);
  const raw = (map.get(AQP.types) ?? '').split(',').map((s) => s.trim()).filter(Boolean);
  const eventTypes = known.filter((k) => raw.includes(k));
  if (map.has(AQP.types) && eventTypes.length !== new Set(raw).size) invalid = true;

  let entityType: string | undefined;
  let entityId: string | undefined;
  const varlik = map.get(AQP.entity);
  if (varlik !== null) {
    const i = varlik.indexOf(':');
    const t = i > 0 ? varlik.slice(0, i) : '';
    const id = i > 0 ? varlik.slice(i + 1) : '';
    if (ENTITY_TYPES.some((e) => e.value === t) && ENTITY_ID_RE.test(id)) { entityType = t; entityId = id; } else invalid = true;
  }
  const yapan = map.get(AQP.actor);
  const actorUserId = yapan !== null && USER_ID_RE.test(yapan) ? yapan : undefined;
  if (yapan !== null && !actorUserId) invalid = true;
  const date = (name: string) => { const v = map.get(name); if (v === null) return undefined; if (isCalendarDate(v)) return v; invalid = true; return undefined; };
  const from = date(AQP.from);
  let to = date(AQP.to);
  if (from && to && to < from) { to = undefined; invalid = true; }
  return { filter: { eventTypes, entityType, entityId, actorUserId, from, to }, invalid };
}

export function toAuditParams(f: AuditFilter): Params {
  return {
    [AQP.types]: f.eventTypes.length ? f.eventTypes.join(',') : null,
    [AQP.entity]: f.entityType && f.entityId ? `${f.entityType}:${f.entityId}` : null,
    [AQP.actor]: f.actorUserId ?? null,
    [AQP.from]: f.from ?? null,
    [AQP.to]: f.to ?? null,
  };
}

/** True when the URL already equals the canonical form of the parsed filter (no junk, no repeats). */
export function isCanonicalAudit(map: ParamMap, f: AuditFilter): boolean {
  const canonical = toAuditParams(f);
  return Object.values(AQP).every((name) => {
    const all = map.getAll(name);
    const expected = canonical[name] as string | null;
    return expected === null ? all.length === 0 : all.length === 1 && all[0] === expected;
  });
}

export function toAuditEventsQuery(f: AuditFilter, cursor?: string): AuditEventsQuery {
  return {
    pageSize: AUDIT_PAGE_SIZE,
    ...(cursor ? { cursor } : {}),
    ...(f.eventTypes.length ? { eventType: f.eventTypes } : {}),
    ...(f.entityType && f.entityId ? { entityType: f.entityType, entityId: f.entityId } : {}),
    ...(f.actorUserId ? { actorUserId: f.actorUserId } : {}),
    ...(f.from ? { from: istanbulMidnightUtc(f.from) } : {}),
    ...(f.to ? { to: istanbulMidnightUtc(f.to, 1) } : {}),
  };
}
