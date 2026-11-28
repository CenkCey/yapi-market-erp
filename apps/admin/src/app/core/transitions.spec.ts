import { ADMIN_TRANSITIONS, transitionsFrom } from './transitions';
import { eventLine } from '../detail/detail';
import { safeReturn } from './format';

describe('admin transition table (ADR-057 P3)', () => {
  const targets = (s: string) => transitionsFrom(s).map((t) => t.to);
  it('OPEN', () => expect(targets('OPEN')).toEqual(['IN_PROGRESS', 'WAITING_ON_CUSTOMER', 'RESOLVED']));
  it('IN_PROGRESS', () => expect(targets('IN_PROGRESS')).toEqual(['WAITING_ON_CUSTOMER', 'RESOLVED']));
  it('WAITING_ON_CUSTOMER', () => expect(targets('WAITING_ON_CUSTOMER')).toEqual(['IN_PROGRESS', 'RESOLVED']));
  it('RESOLVED', () => expect(targets('RESOLVED')).toEqual(['IN_PROGRESS']));
  it('CLOSED is terminal', () => expect(targets('CLOSED')).toEqual([]));
  it('unknown status offers nothing', () => expect(targets('SOMETHING_NEW')).toEqual([]));
  it('never offers OPEN, CLOSED or the unchanged status', () => {
    for (const [from, list] of Object.entries(ADMIN_TRANSITIONS)) {
      for (const t of list) expect([from, 'OPEN', 'CLOSED']).not.toContain(t.to);
    }
  });
});

describe('eventLine', () => {
  const base = { fromStatus: null, toStatus: null, fromPriority: null, toPriority: null };
  it('hides VIEWED and CREATED, shows an unknown type generically', () => {
    expect(eventLine({ ...base, eventType: 'VIEWED' })).toBeNull();
    expect(eventLine({ ...base, eventType: 'CREATED' })).toBeNull();
    expect(eventLine({ ...base, eventType: 'SOMETHING' })).toBe('Güncelleme');
  });
  it('renders status and priority changes, and falls back when a priority is null', () => {
    expect(eventLine({ ...base, eventType: 'STATUS_CHANGED', fromStatus: 'OPEN', toStatus: 'RESOLVED' })).toBe('Durum: Açık → Çözüldü');
    expect(eventLine({ ...base, eventType: 'PRIORITY_CHANGED', fromPriority: 'LOW', toPriority: 'HIGH' })).toBe('Öncelik: Düşük → Yüksek');
    expect(eventLine({ ...base, eventType: 'PRIORITY_CHANGED' })).toBe('Öncelik değişti');
  });
});

describe('safeReturn', () => {
  it('allows only /talepler paths without query or host', () => {
    expect(safeReturn('/talepler/abc')).toBe('/talepler/abc');
    for (const bad of ['https://evil.example', '//evil', '/other', '/talepler?x=1', '/talepler\\x', null, '']) expect(safeReturn(bad)).toBeNull();
  });
});
