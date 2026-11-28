import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, AUDIT_EVENT_TYPES, AuditEvent } from '@yapi/shared-client';
import { of } from 'rxjs';
import { SessionService } from '../core/session.service';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { routes } from '../app.routes';
import { UserDetailComponent } from '../users/user-detail';
import { EVENT_INFO, auditValidationMessage, changeSummary, entityView, formatAuditValue, istanbulMidnightUtc } from './audit-format';
import { AuditListComponent } from './audit-list';
import { isCanonicalAudit, parseAuditQuery, toAuditEventsQuery, toAuditParams } from './audit-query';

const UID = '7c2d0000-0000-4000-8000-00000000e113';
const problem = (status: number, code: string, fieldErrors: Record<string, string[]> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: 'z', errors: fieldErrors } as never);
const ev = (id: number, over: Partial<AuditEvent> = {}): AuditEvent => ({
  id, occurredAt: '2026-11-26T09:15:00Z', eventType: 'UserRolesChanged', entityType: 'User', entityId: UID,
  changes: [{ field: 'roles', old: 'Shelf', new: 'Shelf,Sales' }], traceId: 'trace-1', actor: { userId: 'a1', displayName: 'Mehmet Demir' }, ...over,
});
const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const q = (o: Record<string, string>) => convertToParamMap(o);

describe('audit format', () => {
  it('labels all 14 event types and keeps the set in sync with the contract', () => {
    expect(Object.keys(EVENT_INFO).sort()).toEqual([...AUDIT_EVENT_TYPES].sort());
    expect(Object.keys(EVENT_INFO)).toHaveLength(14);
    expect(EVENT_INFO['UserCreated']).toEqual({ label: 'Kullanıcı oluşturuldu', category: 'Kullanıcı' });
    expect(EVENT_INFO['VariantUnitChanged'].category).toBe('Katalog');
    expect(EVENT_INFO['SupplierMappingReplaced'].label).toBe('Tedarikçi eşlemesi güncellendi');
  });

  it('formats values: roles by Turkish label, isActive as Aktif/Pasif, null as (yok), the rest verbatim', () => {
    expect(formatAuditValue('roles', 'Sales,Shelf')).toBe('Satış, Reyon');
    expect(formatAuditValue('roles', 'Future')).toBe('Future');
    expect(formatAuditValue('isActive', 'true')).toBe('Aktif');
    expect(formatAuditValue('isActive', 'false')).toBe('Pasif');
    expect(formatAuditValue('price', '12.50')).toBe('12.50');
    expect(formatAuditValue('price', null)).toBe('(yok)');
    expect(changeSummary({ field: 'displayName', old: 'A', new: 'B' })).toBe('Görünen ad: A → B');
    expect(changeSummary({ field: 'zzz', old: null, new: '1' })).toBe('zzz: (yok) → 1');
  });

  it('entity links follow the rules and fall back to plain text', () => {
    expect(entityView({ entityType: 'User', entityId: UID }, ['Users.Manage'])).toMatchObject({ text: 'Kullanıcı', shortId: '7c2d…e113', link: ['/yonetim/kullanicilar', UID] });
    expect(entityView({ entityType: 'User', entityId: UID }, ['Audit.View']).link).toBeNull();
    expect(entityView({ entityType: 'User', entityId: 'nope' }, ['Users.Manage'])).toMatchObject({ text: 'User', shortId: 'nope', link: null });
    expect(entityView({ entityType: 'Variant', entityId: '42' }, []).link).toEqual(['/urunler', '42']);
    expect(entityView({ entityType: 'Variant', entityId: 'x' }, []).link).toBeNull();
    expect(entityView({ entityType: 'Supplier', entityId: '7' }, ['Supplier.Manage'])).toMatchObject({ link: ['/tedarikciler'], queryParams: { duzenle: '7' } });
    expect(entityView({ entityType: 'Supplier', entityId: '7' }, ['Catalog.Read'])).toMatchObject({ link: ['/tedarikciler'] });
    expect(entityView({ entityType: 'Supplier', entityId: '7' }, []).link).toBeNull();
    expect(entityView({ entityType: 'Other', entityId: '9' }, ['Users.Manage'])).toMatchObject({ text: 'Other', shortId: '9', link: null });
  });

  it('maps 400 field errors to the spec texts', () => {
    expect(auditValidationMessage({ entityId: ['x'] })).toBe('Varlık türü ve kimliği birlikte girilmeli.');
    expect(auditValidationMessage({ 'request.EntityType': ['x'] })).toBe('Varlık türü ve kimliği birlikte girilmeli.');
    expect(auditValidationMessage({ actorUserId: ['x'] })).toBe('Geçersiz kullanıcı.');
    expect(auditValidationMessage({ from: ['x'] })).toBe('Geçersiz tarih aralığı.');
    expect(auditValidationMessage({ to: ['x'] })).toBe('Geçersiz tarih aralığı.');
  });

  it('converts Istanbul calendar dates to UTC with an exclusive end', () => {
    expect(istanbulMidnightUtc('2026-11-01')).toBe('2026-10-31T21:00:00Z');
    expect(istanbulMidnightUtc('2026-11-26', 1)).toBe('2026-11-26T21:00:00Z');
    expect(istanbulMidnightUtc('2026-12-31', 1)).toBe('2026-12-31T21:00:00Z');
  });
});

describe('audit query', () => {
  it('parses the URL, dropping invalid values and reporting them', () => {
    const ok = parseAuditQuery(q({ tur: 'UserCreated,UserRolesChanged', varlik: `User:${UID}`, yapan: UID, baslangic: '2026-11-01', bitis: '2026-11-26' }));
    expect(ok.invalid).toBe(false);
    expect(ok.filter).toEqual({ eventTypes: ['UserCreated', 'UserRolesChanged'], entityType: 'User', entityId: UID, actorUserId: UID, from: '2026-11-01', to: '2026-11-26' });
    const bad = parseAuditQuery(q({ tur: 'UserCreated,Bogus', varlik: 'Moon:1', yapan: 'x', baslangic: '2026-13-40', bitis: 'abc' }));
    expect(bad.invalid).toBe(true);
    expect(bad.filter).toEqual({ eventTypes: ['UserCreated'], entityType: undefined, entityId: undefined, actorUserId: undefined, from: undefined, to: undefined });
    expect(parseAuditQuery(q({ varlik: 'User' })).invalid).toBe(true);
    expect(parseAuditQuery(q({ baslangic: '2026-11-10', bitis: '2026-11-01' })).filter.to).toBeUndefined();
  });

  it('splits varlik at the first colon', () => {
    expect(parseAuditQuery(q({ varlik: 'Supplier:12' })).filter).toMatchObject({ entityType: 'Supplier', entityId: '12' });
  });

  it('maps the filter to the API query: repeated eventType, entity pair, Istanbul from and exclusive to, cursor only when given', () => {
    const { filter } = parseAuditQuery(q({ tur: 'UserCreated,UserDeactivated', varlik: 'Variant:5', yapan: UID, baslangic: '2026-11-01', bitis: '2026-11-26' }));
    expect(toAuditEventsQuery(filter)).toEqual({
      pageSize: 25, eventType: ['UserCreated', 'UserDeactivated'], entityType: 'Variant', entityId: '5', actorUserId: UID,
      from: '2026-10-31T21:00:00Z', to: '2026-11-26T21:00:00Z',
    });
    expect(toAuditEventsQuery(filter, 'cur').cursor).toBe('cur');
    expect(toAuditEventsQuery(parseAuditQuery(q({})).filter)).toEqual({ pageSize: 25 });
  });

  it('canonical params round-trip and junk is not canonical', () => {
    const { filter } = parseAuditQuery(q({ tur: 'UserCreated', varlik: 'User:abc' }));
    expect(toAuditParams(filter)).toMatchObject({ tur: 'UserCreated', varlik: 'User:abc', yapan: null, baslangic: null, bitis: null });
    expect(isCanonicalAudit(q({ tur: 'UserCreated', varlik: 'User:abc' }), filter)).toBe(true);
    expect(isCanonicalAudit(q({ tur: 'UserCreated', varlik: 'User:abc', yapan: 'x' }), filter)).toBe(false);
  });
});

function sessionProvider(permissions: string[]) {
  return { provide: SessionService, useValue: { currentUser: signal({ userId: 'me', userName: 'mgr', permissions }) } };
}

async function setup(api: Record<string, unknown>, opts: { permissions?: string[]; query?: Record<string, string> } = {}) {
  TestBed.configureTestingModule({
    imports: [AuditListComponent],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: { listUsers: vi.fn().mockResolvedValue({ items: [{ userId: UID, displayName: 'Ayşe Kaya' }], totalCount: 1 }), ...api } },
      sessionProvider(opts.permissions ?? ['Audit.View', 'Users.Manage']),
      { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(opts.query ?? {})) } },
    ],
  });
  const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(AuditListComponent);
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const btn = (label: string) => Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label);
  return { fixture, el, nav, flush, btn };
}

describe('AuditListComponent', () => {
  afterEach(() => vi.useRealTimers());

  it('without Audit.View shows forbidden and sends no request', async () => {
    const list = vi.fn();
    const t = await setup({ listAuditEvents: list }, { permissions: ['Users.Manage'] });
    expect(text(t.el)).toContain('Bu sayfayı görüntüleme yetkiniz yok.');
    expect(list).not.toHaveBeenCalled();
    expect(t.el.querySelector('.filters')).toBeNull();
  });

  it('first request uses page size 25; rows are grouped by day with labels, category, actor and entity link', async () => {
    const list = vi.fn().mockResolvedValue({ items: [ev(2), ev(1, { actor: null, eventType: 'UserPasswordReset', changes: [], traceId: null })], nextCursor: null });
    const t = await setup({ listAuditEvents: list });
    expect(list).toHaveBeenCalledWith({ pageSize: 25 });
    expect(t.el.querySelectorAll('tbody').length).toBe(1);
    expect(t.el.querySelector('th[scope=rowgroup]')?.getAttribute('colspan')).toBe('6');
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(2);
    expect(text(t.el)).toContain('Roller değiştirildi');
    expect(text(t.el)).toContain('Kullanıcı');
    expect(text(t.el)).toContain('Mehmet Demir');
    expect(text(t.el)).toContain('Sistem');
    expect(text(t.el)).toContain('Roller: Reyon → Reyon, Satış');
    expect(text(t.el)).toContain('Değer kaydı yok');
    expect(t.el.querySelector('a[href="/yonetim/kullanicilar/' + UID + '"]')).not.toBeNull();
    expect(t.el.querySelectorAll('table button[aria-expanded]').length).toBe(1);
    expect(text(t.el)).toContain('Tüm kayıtlar gösterildi.');
  });

  it('shows the raw name and "Bilinmeyen olay" for an unknown event type', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1, { eventType: 'FutureThing' })], nextCursor: null }) });
    expect(text(t.el)).toContain('FutureThing');
    expect(text(t.el)).toContain('Bilinmeyen olay');
  });

  it('renders every one of the 14 labels', async () => {
    const items = AUDIT_EVENT_TYPES.map((type, i) => ev(i + 1, { eventType: type }));
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items, nextCursor: null }) });
    for (const type of AUDIT_EVENT_TYPES) expect(text(t.el)).toContain(EVENT_INFO[type].label);
    expect(text(t.el)).not.toContain('Bilinmeyen olay');
  });

  it('expands a row: Önce/Sonra values, trace id; valueless events show the security line', async () => {
    const t = await setup({
      listAuditEvents: vi.fn().mockResolvedValue({
        items: [ev(2), ev(1, { eventType: 'UserPasswordReset', changes: [], traceId: 't9' })], nextCursor: null,
      }),
    });
    const buttons = Array.from(t.el.querySelectorAll<HTMLButtonElement>('table button[aria-expanded]'));
    expect(buttons).toHaveLength(2);
    buttons[0].click();
    buttons[1].click();
    await t.flush();
    expect(buttons[0].getAttribute('aria-controls')).toBe('ad-2');
    expect(text(t.el.querySelector('#ad-2'))).toContain('Önce Reyon');
    expect(text(t.el.querySelector('#ad-2'))).toContain('Sonra Reyon, Satış');
    expect(text(t.el.querySelector('#ad-2'))).toContain('trace-1');
    expect(text(t.el.querySelector('#ad-1'))).toContain('Güvenlik gereği değer kaydedilmez.');
    expect(text(t.el.querySelector('#ad-1'))).toContain('t9');
  });

  it('hides the expand button when there is neither change nor trace id', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1, { changes: [], traceId: null })], nextCursor: null }) });
    expect(t.el.querySelector('table button[aria-expanded]')).toBeNull();
  });

  it('load more sends the opaque cursor, appends without duplicates, keeps expanded rows and announces the count', async () => {
    const list = vi.fn()
      .mockResolvedValueOnce({ items: [ev(3), ev(2)], nextCursor: 'CUR=_-' })
      .mockResolvedValueOnce({ items: [ev(2), ev(1)], nextCursor: null });
    const t = await setup({ listAuditEvents: list });
    t.el.querySelector<HTMLButtonElement>('table button[aria-expanded]')!.click();
    await t.flush();
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    expect(list).toHaveBeenLastCalledWith({ pageSize: 25, cursor: 'CUR=_-' });
    expect(t.el.querySelectorAll('tbody tr:not(.day-row):not(.audit-detail)').length).toBe(3);
    expect(t.el.querySelector('#ad-3')).not.toBeNull();
    expect(text(t.el)).toContain('1 kayıt daha yüklendi.');
    expect(text(t.el)).toContain('Tüm kayıtlar gösterildi.');
  });

  it('load more failure shows an inline alert and a retry label; the list stays', async () => {
    const list = vi.fn().mockResolvedValueOnce({ items: [ev(2)], nextCursor: 'c' }).mockRejectedValueOnce(problem(503, 'SERVICE_BUSY'));
    const t = await setup({ listAuditEvents: list });
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    expect(text(t.el.querySelector('.pager'))).toContain('Daha eski kayıtlar yüklenemedi.');
    expect(t.btn('Tekrar dene')).toBeDefined();
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBeGreaterThan(0);
  });

  it('a 400 on the cursor restarts from the first page with a status note', async () => {
    const list = vi.fn()
      .mockResolvedValueOnce({ items: [ev(2)], nextCursor: 'old' })
      .mockRejectedValueOnce(problem(400, 'VALIDATION_FAILED', { cursor: ['bad'] }))
      .mockResolvedValueOnce({ items: [ev(9)], nextCursor: null });
    const t = await setup({ listAuditEvents: list });
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    await t.flush();
    expect(list).toHaveBeenCalledTimes(3);
    expect(list).toHaveBeenLastCalledWith({ pageSize: 25 });
    expect(text(t.el)).toContain('Liste yenilendi, baştan gösteriliyor.');
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(1);
  });

  it('empty without filter and with filter', async () => {
    const none = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [], nextCursor: null }) });
    expect(text(none.el)).toContain('Henüz denetim kaydı yok');
    expect(text(none.el)).toContain('Kullanıcı ve katalog değişiklikleri yapıldıkça burada görünür.');
    TestBed.resetTestingModule();
    const filtered = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [], nextCursor: null }) }, { query: { yapan: UID } });
    expect(text(filtered.el)).toContain('Bu filtrelerle eşleşen kayıt yok');
    filtered.el.querySelectorAll<HTMLButtonElement>('button').forEach((b) => { if (text(b) === 'Filtreleri temizle') b.click(); });
    expect(filtered.nav).toHaveBeenCalled();
  });

  it('shows the loading skeleton before data arrives', async () => {
    let resolve!: (v: unknown) => void;
    const t = await setup({ listAuditEvents: vi.fn().mockReturnValue(new Promise((r) => (resolve = r))) });
    expect(t.el.querySelector('.skeleton[aria-busy=true]')).not.toBeNull();
    resolve({ items: [ev(1)], nextCursor: null });
    await t.flush();
    expect(t.el.querySelector('.skeleton')).toBeNull();
  });

  it('error state offers retry; forbidden from the API shows no retry', async () => {
    const list = vi.fn().mockRejectedValueOnce(problem(500, 'X')).mockResolvedValueOnce({ items: [ev(1)], nextCursor: null });
    const t = await setup({ listAuditEvents: list });
    expect(text(t.el)).toContain('Denetim kaydı yüklenemedi.');
    t.btn('Tekrar dene')!.click();
    await t.flush();
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(1);
    TestBed.resetTestingModule();
    const denied = await setup({ listAuditEvents: vi.fn().mockRejectedValue(problem(403, 'FORBIDDEN')) });
    expect(text(denied.el)).toContain('Bu sayfayı görüntüleme yetkiniz yok.');
    expect(denied.btn('Tekrar dene')).toBeUndefined();
  });

  it('a 400 on the first page with no list yet shows the mapped message', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockRejectedValue(problem(400, 'VALIDATION_FAILED', { actorUserId: ['x'] })) });
    expect(text(t.el)).toContain('Geçersiz kullanıcı.');
  });

  type Internals = { load(): Promise<void>; loadMore(): Promise<void>; filter: { set(v: unknown): void } };

  it('a 400 after a real filter change keeps the last good page and shows the mapped message', async () => {
    const list = vi.fn().mockResolvedValueOnce({ items: [ev(1)], nextCursor: 'c' }).mockRejectedValueOnce(problem(400, 'VALIDATION_FAILED', { from: ['x'] }));
    const t = await setup({ listAuditEvents: list });
    const cmp = t.fixture.componentInstance as unknown as Internals;
    cmp.filter.set({ ...parseAuditQuery(q({})).filter, from: '2026-11-01' });
    await cmp.load();
    await t.flush();
    expect(list).toHaveBeenLastCalledWith({ pageSize: 25, from: '2026-10-31T21:00:00Z' });
    expect(text(t.el)).toContain('Geçersiz tarih aralığı.');
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(1);
    expect(t.btn('Daha fazla yükle')).toBeUndefined();
  });

  const deferred = () => { let resolve!: (v: unknown) => void; const promise = new Promise((r) => (resolve = r)); return { promise, resolve }; };

  it('a first-page response overtaken by a newer filter change is dropped', async () => {
    const a = deferred(); const b = deferred();
    const list = vi.fn().mockResolvedValueOnce({ items: [ev(1)], nextCursor: null }).mockReturnValueOnce(a.promise).mockReturnValueOnce(b.promise);
    const t = await setup({ listAuditEvents: list });
    const cmp = t.fixture.componentInstance as unknown as Internals;
    const p1 = cmp.load();
    const p2 = cmp.load();
    b.resolve({ items: [ev(20)], nextCursor: null });
    await p2;
    a.resolve({ items: [ev(10)], nextCursor: null });
    await p1;
    await t.flush();
    expect(t.el.querySelector('#ad-10')).toBeNull();
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(1);
    expect(text(t.el)).toContain('Mehmet Demir');
  });

  it('a load-more response overtaken by a filter change is not appended', async () => {
    const more = deferred(); const fresh = deferred();
    const list = vi.fn().mockResolvedValueOnce({ items: [ev(5)], nextCursor: 'c' }).mockReturnValueOnce(more.promise).mockReturnValueOnce(fresh.promise);
    const t = await setup({ listAuditEvents: list });
    const cmp = t.fixture.componentInstance as unknown as Internals;
    const pm = cmp.loadMore();
    const pl = cmp.load();
    fresh.resolve({ items: [ev(7)], nextCursor: null });
    await pl;
    more.resolve({ items: [ev(4)], nextCursor: 'z' });
    await pm;
    await t.flush();
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(1);
    expect(t.btn('Daha fazla yükle')).toBeUndefined();
  });

  it('a filter change after load more clears the cursor', async () => {
    const list = vi.fn()
      .mockResolvedValueOnce({ items: [ev(5)], nextCursor: 'c' })
      .mockResolvedValueOnce({ items: [ev(4)], nextCursor: 'c2' })
      .mockResolvedValueOnce({ items: [ev(9)], nextCursor: null });
    const t = await setup({ listAuditEvents: list });
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    await (t.fixture.componentInstance as unknown as Internals).load();
    await t.flush();
    expect(list).toHaveBeenLastCalledWith({ pageSize: 25 });
    expect(t.btn('Daha fazla yükle')).toBeUndefined();
    expect(t.el.querySelectorAll('tbody tr:not(.day-row)').length).toBe(1);
  });

  it('opening the Olay türü panel focuses its first checkbox', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    document.body.appendChild(t.el);
    t.el.querySelector<HTMLButtonElement>('button.filter-pill')!.click();
    await t.flush();
    expect(document.activeElement).toBe(t.el.querySelector('#audit-types-panel input[type=checkbox]'));
    t.el.remove();
  });

  it('a repeated load-more count is still published to the live region', async () => {
    const list = vi.fn().mockResolvedValueOnce({ items: [ev(9)], nextCursor: 'a' }).mockResolvedValueOnce({ items: [ev(8)], nextCursor: 'b' }).mockResolvedValueOnce({ items: [ev(7)], nextCursor: null });
    const t = await setup({ listAuditEvents: list });
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    expect(text(t.el.querySelector('[aria-live=polite]'))).toBe('1 kayıt daha yüklendi.');
  });

  it('deep link filters reach the API and the URL is normalised once when junk is present', async () => {
    const list = vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null });
    const t = await setup({ listAuditEvents: list }, { query: { varlik: `User:${UID}`, tur: 'UserCreated,Bogus' } });
    expect(list).toHaveBeenCalledWith({ pageSize: 25, eventType: ['UserCreated'], entityType: 'User', entityId: UID });
    expect(text(t.el)).toContain('Geçersiz filtre kaldırıldı.');
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ replaceUrl: true }));
    TestBed.resetTestingModule();
    const actor = vi.fn().mockResolvedValue({ items: [], nextCursor: null });
    await setup({ listAuditEvents: actor }, { query: { yapan: UID } });
    expect(actor).toHaveBeenCalledWith({ pageSize: 25, actorUserId: UID });
  });

  it('entity filter needs type and id together: one alone shows the error and navigates nowhere', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    t.nav.mockClear();
    const select = t.el.querySelector<HTMLSelectElement>('#f-etype')!;
    select.value = 'User';
    select.dispatchEvent(new Event('change'));
    await t.flush();
    expect(text(t.el)).not.toContain('Varlık türü ve kimliği birlikte girilmeli.');
    const id0 = t.el.querySelector<HTMLInputElement>('#f-eid')!;
    id0.dispatchEvent(new Event('blur'));
    await t.flush();
    expect(text(t.el)).toContain('Varlık türü ve kimliği birlikte girilmeli.');
    expect(t.nav).not.toHaveBeenCalled();
    const id = t.el.querySelector<HTMLInputElement>('#f-eid')!;
    id.value = UID;
    id.dispatchEvent(new Event('blur'));
    await t.flush();
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ varlik: `User:${UID}` }) }));
  });

  it('end date before start date shows the error and sends nothing', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    t.nav.mockClear();
    const from = t.el.querySelector<HTMLInputElement>('#f-from')!;
    from.value = '2026-11-10';
    from.dispatchEvent(new Event('change'));
    await t.flush();
    t.nav.mockClear();
    const to = t.el.querySelector<HTMLInputElement>('#f-to')!;
    to.value = '2026-11-01';
    to.dispatchEvent(new Event('change'));
    await t.flush();
    expect(text(t.el)).toContain('Bitiş tarihi başlangıçtan önce olamaz.');
    expect(t.nav).not.toHaveBeenCalled();
  });

  it('event type changes are debounced 250 ms into one navigation with the comma list', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    t.nav.mockClear();
    t.el.querySelector<HTMLButtonElement>('button.filter-pill')!.click();
    await t.flush();
    vi.useFakeTimers();
    const boxes = t.el.querySelectorAll<HTMLInputElement>('#audit-types-panel input[type=checkbox]');
    expect(boxes).toHaveLength(14);
    boxes[2].checked = true; boxes[2].dispatchEvent(new Event('change'));
    boxes[0].checked = true; boxes[0].dispatchEvent(new Event('change'));
    vi.advanceTimersByTime(200);
    expect(t.nav).not.toHaveBeenCalled();
    vi.advanceTimersByTime(60);
    expect(t.nav).toHaveBeenCalledTimes(1);
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ tur: 'UserCreated,UserRolesChanged' }) }));
  });

  it('Esc closes the Olay türü panel and returns focus to its button', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    const pill = t.el.querySelector<HTMLButtonElement>('button.filter-pill')!;
    pill.click();
    await t.flush();
    expect(pill.getAttribute('aria-expanded')).toBe('true');
    const panel = t.el.querySelector('#audit-types-panel')!;
    panel.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await t.flush();
    expect(t.el.querySelector('#audit-types-panel')).toBeNull();
    expect(pill.getAttribute('aria-expanded')).toBe('false');
    expect(document.activeElement).toBe(pill);
  });

  it('load more shows the loading label with aria-disabled and ignores a second click', async () => {
    let resolve!: (v: unknown) => void;
    const list = vi.fn().mockResolvedValueOnce({ items: [ev(2)], nextCursor: 'c' }).mockReturnValueOnce(new Promise((r) => (resolve = r)));
    const t = await setup({ listAuditEvents: list });
    t.btn('Daha fazla yükle')!.click();
    await t.flush();
    const busy = t.btn('Yükleniyor…')!;
    expect(busy.getAttribute('aria-disabled')).toBe('true');
    busy.click();
    expect(list).toHaveBeenCalledTimes(2);
    resolve({ items: [ev(1)], nextCursor: null });
    await t.flush();
    expect(text(t.el)).toContain('Tüm kayıtlar gösterildi.');
  });

  it('an active actor filter missing from the picker shows a fallback option; without a picker it shows a removable chip', async () => {
    const other = '00000000-0000-4000-8000-000000000000';
    const list = vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null });
    const t = await setup({ listAuditEvents: list }, { query: { yapan: other } });
    expect(text(t.el.querySelector('#f-actor'))).toContain('Bilinmeyen kullanıcı (0000…0000)');
    TestBed.resetTestingModule();
    const n = await setup({ listAuditEvents: list }, { permissions: ['Audit.View'], query: { yapan: other } });
    expect(n.el.querySelector('#f-actor')).toBeNull();
    expect(text(n.el)).toContain('Yapan: 0000…0000');
    n.nav.mockClear();
    n.btn('Kaldır')!.click();
    expect(n.nav).toHaveBeenCalled();
  });

  it('row buttons carry unique accessible names', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    expect(t.el.querySelector('[aria-label="Yapan filtresi: Mehmet Demir"]')).not.toBeNull();
    expect(t.el.querySelector('table button[aria-expanded]')?.getAttribute('aria-label')).toMatch(/^Ayrıntı: Roller değiştirildi, /);
  });

  it('the actor picker lists users once and is hidden without Users.Manage or when it fails', async () => {
    const list = vi.fn().mockResolvedValue({ items: [], nextCursor: null });
    const withUsers = await setup({ listAuditEvents: list });
    expect(text(withUsers.el.querySelector('#f-actor'))).toContain('Ayşe Kaya');
    TestBed.resetTestingModule();
    const listUsers = vi.fn();
    const noManage = await setup({ listAuditEvents: list, listUsers }, { permissions: ['Audit.View'] });
    expect(noManage.el.querySelector('#f-actor')).toBeNull();
    expect(listUsers).not.toHaveBeenCalled();
    TestBed.resetTestingModule();
    const failing = await setup({ listAuditEvents: list, listUsers: vi.fn().mockRejectedValue(problem(500, 'X')) });
    expect(failing.el.querySelector('#f-actor')).toBeNull();
  });

  it('the per-row actor shortcut applies the Yapan filter', async () => {
    const t = await setup({ listAuditEvents: vi.fn().mockResolvedValue({ items: [ev(1)], nextCursor: null }) });
    t.nav.mockClear();
    t.btn('Bu kullanıcının işlemleri')!.click();
    expect(t.nav).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ yapan: 'a1' }) }));
  });
});

describe('audit permission gating', () => {
  it('route exists with authGuard and the nav entry needs Audit.View', () => {
    const route = routes.find((r) => r.path === 'yonetim/denetim');
    expect(route?.canActivate?.length).toBe(1);
    const entries = (perms: string[]) =>
      visibleNavGroups(NAV_GROUPS, perms, (p) => p === '/yonetim/denetim').flatMap((g) => g.items.map((i) => i.path));
    expect(entries(['Audit.View'])).toEqual(['/yonetim/denetim']);
    expect(entries(['Users.Manage'])).toEqual([]);
  });

  async function detail(permissions: string[]) {
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes),
        { provide: ApiClient, useValue: { getUser: vi.fn().mockResolvedValue({ value: { userId: UID, userName: 'ayse', displayName: 'Ayşe', roles: ['Shelf'], isActive: true, mustChangePassword: false, createdAt: '2026-11-01T08:00:00Z', deactivatedAt: null, etag: '"u"' }, etag: '"u"' }) } },
        sessionProvider(permissions),
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ userId: UID })) } },
      ],
    });
    const fixture = TestBed.createComponent(UserDetailComponent);
    await fixture.whenStable();
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('Card E shows both deep links with Audit.View and is absent without it', async () => {
    const el = await detail(['Users.Manage', 'Audit.View']);
    expect(text(el)).toContain('Kayıtlar');
    const hrefs = Array.from(el.querySelectorAll('a')).map((a) => decodeURIComponent(a.getAttribute('href') ?? ''));
    expect(hrefs).toContain(`/yonetim/denetim?varlik=User:${UID}`);
    expect(hrefs).toContain(`/yonetim/denetim?yapan=${UID}`);
    TestBed.resetTestingModule();
    expect(text(await detail(['Users.Manage']))).not.toContain('Bu kullanıcıyla ilgili değişiklikler');
  });
});

describe('audit field labels and redacted markers (S4)', () => {
  it('labels the catalog fields and shows supplier contact markers in Turkish', async () => {
    const { fieldLabel, formatAuditValue } = await import('./audit-format');
    expect(fieldLabel('shelfMinimum')).toBe('Raf minimum');
    expect(fieldLabel('targetStock')).toBe('Hedef stok');
    expect(fieldLabel('salesPrice')).toBe('Satış fiyatı');
    expect(formatAuditValue('phone', 'cleared')).toBe('Silindi');
    expect(formatAuditValue('address', 'changed')).toBe('Değiştirildi');
    expect(formatAuditValue('contactName', null)).toBe('(yok)');
    expect(formatAuditValue('shelfMinimum', 'set')).toBe('set');
  });
});
