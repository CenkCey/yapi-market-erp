import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, InvalidResponseError, NetworkError } from '@yapi/shared-client';
import { of } from 'rxjs';
import { routes } from '../app.routes';
import { SessionService } from '../core/session.service';
import { NAV_GROUPS, visibleNavGroups } from '../shell/nav.config';
import { clearTrace, recordTrace, traceIdPart, lastTraceId } from './support-context';
import { actorText, eventText, retryMinutes, supportFailure, visibleEvents, when } from './support-format';
import { SupportActionsComponent } from './support-actions';
import { SupportDetailComponent, buildThread } from './support-detail';
import { SupportListComponent, parseListQuery } from './support-list';
import { SupportNewComponent, validateDraft } from './support-new';

const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const problem = (status: number, code: string, retry?: number, errors: Record<string, string[]> = {}) =>
  new ApiError(status, { code, status, title: 't', detail: 'd', type: 'x', traceId: '00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01', errors } as never, retry);
const session = (permissions: string[]) => ({ provide: SessionService, useValue: { currentUser: signal({ userId: 'u', userName: 'u', permissions }) } });

const msg = (id: number, own: boolean, over = {}) => ({ messageId: id, authorRealm: own ? 'COMPANY' : 'PLATFORM', authorDisplayName: own ? 'Ali' : 'Ayşe (Destek)', isOwn: own, body: `m${id}`, createdAt: `2026-11-27T10:0${id}:00Z`, ...over });
const ev = (id: number, type: string, over = {}) => ({ eventId: id, eventType: type, fromStatus: null, toStatus: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ayşe', traceId: null, occurredAt: `2026-11-27T10:0${id}:30Z`, ...over });
const detail = (over = {}) => ({
  supportRequestId: 'r1', number: 12, category: 'ERROR', priority: 'NORMAL', title: 'Stok sayılmıyor', status: 'OPEN', requesterDisplayName: 'Ali', isOwn: true,
  createdAt: '2026-11-27T10:00:00Z', updatedAt: '2026-11-27T10:05:00Z', etag: '"e1"', clientChannel: 'web', appVersion: null, route: '/stok', lastTraceId: null,
  messages: [msg(1, true)], events: [ev(1, 'CREATED', { actorRealm: 'COMPANY' })], ...over,
});

describe('support format and context', () => {
  it('VIEWED is dropped and unknown event types read as a generic line', () => {
    expect(visibleEvents([{ eventType: 'VIEWED' }, { eventType: 'CREATED' }]).length).toBe(1);
    expect(eventText({ eventType: 'SOMETHING_NEW', fromStatus: null, toStatus: null })).toBe('Güncelleme');
    expect(eventText({ eventType: 'PRIORITY_CHANGED', fromStatus: null, toStatus: null })).toBe('Öncelik değişti');
    expect(eventText({ eventType: 'STATUS_CHANGED', fromStatus: 'OPEN', toStatus: 'RESOLVED' })).toBe('Önceki: Açık, yeni: Çözüldü');
  });
  it('retry minutes round up, minimum 1', () => {
    expect([retryMinutes(61), retryMinutes(1), retryMinutes(undefined), retryMinutes(3600)]).toEqual([2, 1, 1, 60]);
  });
  it('maps failures; network is kept apart', () => {
    expect(supportFailure(problem(429, 'RATE_LIMITED', 125))).toMatchObject({ kind: 'rate', minutes: 3 });
    expect(supportFailure(problem(409, 'STALE_VERSION')).kind).toBe('conflict-stale');
    expect(supportFailure(problem(409, 'INVALID_STATE_TRANSITION')).kind).toBe('conflict-state');
    expect(supportFailure(problem(404, 'NOT_FOUND')).kind).toBe('notFound');
    expect(supportFailure(new NetworkError()).kind).toBe('network');
  });
  it('trace id: 32-hex part of a traceparent; recorded from server errors; cleared', () => {
    expect(traceIdPart('00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01')).toBe('4bf92f3577b34da6a3ce929d0e0e4736');
    expect(traceIdPart('abc.def')).toBe('abc.def');
    expect(traceIdPart('bad value!')).toBeUndefined();
    recordTrace(problem(500, 'X'));
    expect(lastTraceId()).toBe('4bf92f3577b34da6a3ce929d0e0e4736');
    clearTrace();
    expect(lastTraceId()).toBeUndefined();
  });
  it('thread merges status lines by time and skips VIEWED', () => {
    const items = buildThread([msg(1, true), msg(3, false)] as never, [ev(2, 'STATUS_CHANGED', { toStatus: 'IN_PROGRESS' }), ev(4, 'VIEWED')] as never);
    expect(items.map((i) => (i.kind === 'message' ? i.message.body : i.text))).toEqual(['m1', 'Durum: İşlemde', 'm3']);
  });
  it('draft validation trims and limits', () => {
    expect(validateDraft({ category: null, priority: 'NORMAL', title: '  ', body: '' })).toEqual({ category: 'Bir tür seçin.', title: 'Başlık gerekli.', body: 'Açıklama gerekli.' });
    expect(validateDraft({ category: 'ERROR', priority: 'NORMAL', title: 'x'.repeat(121), body: 'y'.repeat(4001) })).toEqual({ title: 'Başlık en çok 120 karakter olabilir.', body: 'Açıklama en çok 4000 karakter olabilir.' });
    expect(validateDraft({ category: 'ERROR', priority: 'NORMAL', title: 'a', body: 'b' })).toEqual({});
  });
  it('list URL: junk falls back; scope=all needs ViewAll', () => {
    const m = (o: Record<string, string>) => convertToParamMap(o);
    expect(parseListQuery(m({ durum: 'X', sayfa: '-2', kapsam: 'tumu' }), false)).toEqual({ status: undefined, scope: 'own', page: 1 });
    expect(parseListQuery(m({ durum: 'RESOLVED', sayfa: '3', kapsam: 'tumu' }), true)).toEqual({ status: 'RESOLVED', scope: 'all', page: 3 });
  });
});

describe('routes and nav', () => {
  it('routes exist, islemler is before :id, nav group Yardım needs Support.Submit', () => {
    const paths = routes.map((r) => r.path);
    expect(paths.indexOf('destek/islemler')).toBeLessThan(paths.indexOf('destek/:id'));
    for (const p of ['destek', 'destek/yeni', 'destek/:id']) expect(routes.find((r) => r.path === p)?.canActivate?.length).toBe(1);
    const entries = (perms: string[]) => visibleNavGroups(NAV_GROUPS, perms, () => true).filter((g) => g.label === 'Yardım').flatMap((g) => g.items.map((i) => i.path));
    expect(entries(['Support.Submit'])).toEqual(['/destek']);
    expect(entries(['Stock.Read'])).toEqual([]);
  });
});

async function mount<T>(cmp: new () => T, api: Record<string, unknown>, opts: { permissions?: string[]; query?: Record<string, string>; id?: string } = {}) {
  TestBed.configureTestingModule({
    imports: [cmp as never],
    providers: [provideRouter([]), { provide: ApiClient, useValue: api }, session(opts.permissions ?? ['Support.Submit']),
      { provide: ActivatedRoute, useValue: { queryParamMap: of(convertToParamMap(opts.query ?? {})), snapshot: { paramMap: convertToParamMap({ id: opts.id ?? 'r1' }) } } }],
  });
  const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(cmp as never) as ReturnType<typeof TestBed.createComponent<T>>;
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const flush = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  const btn = (label: string) => Array.from(el.querySelectorAll<HTMLButtonElement>('button')).find((b) => text(b) === label);
  return { fixture, el, nav, flush, btn, comp: fixture.componentInstance as never as Record<string, (...a: unknown[]) => unknown> };
}

const summaryRow = (over = {}) => ({ supportRequestId: 'r1', number: 12, category: 'ERROR', priority: 'HIGH', title: 'Stok', status: 'WAITING_ON_CUSTOMER', requesterDisplayName: 'Ali', isOwn: true, createdAt: 'a', updatedAt: '2026-11-27T10:00:00Z', etag: '"e"', ...over });

describe('SupportListComponent', () => {
  afterEach(() => vi.useRealTimers());
  it('lists with scope own, shows status text and Yüksek, hides the Manager toggle without ViewAll', async () => {
    const list = vi.fn().mockResolvedValue({ items: [summaryRow()], totalCount: 1, page: 1, pageSize: 20 });
    const t = await mount(SupportListComponent, { listSupportRequests: list });
    expect(list).toHaveBeenCalledWith({ page: 1, pageSize: 20, scope: 'own' });
    expect(text(t.el)).toContain('Yanıtınız bekleniyor');
    expect(text(t.el)).toContain('Yüksek');
    expect(t.el.querySelector('[aria-label="Kapsam"]')).toBeNull();
    expect(text(t.el)).not.toContain('Destek işlemleri');
  });
  it('Manager sees the toggle and requests scope all from the URL', async () => {
    const list = vi.fn().mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 20 });
    const t = await mount(SupportListComponent, { listSupportRequests: list }, { permissions: ['Support.Submit', 'Support.ViewAll'], query: { kapsam: 'tumu', durum: 'OPEN' } });
    expect(list).toHaveBeenCalledWith({ page: 1, pageSize: 20, scope: 'all', status: 'OPEN' });
    expect(text(t.el)).toContain('Bu durumda talep yok.');
    expect(text(t.el)).toContain('Destek işlemleri');
  });
  it('empty own list invites a new request', async () => {
    const t = await mount(SupportListComponent, { listSupportRequests: vi.fn().mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 20 }) });
    expect(text(t.el)).toContain('Henüz destek talebiniz yok.');
  });
});

describe('SupportNewComponent', () => {
  const fill = async (t: Awaited<ReturnType<typeof mount>>) => {
    const c = t.fixture.componentInstance as unknown as { edit(p: object): void };
    c.edit({ category: 'ERROR', title: 'Başlık', body: 'Açıklama' });
  };
  beforeEach(() => sessionStorage.clear());

  it('double submit sends one request, with channel web and route template, then navigates', async () => {
    let done!: (v: unknown) => void;
    const create = vi.fn().mockImplementation(() => new Promise((r) => { done = r; }));
    const t = await mount(SupportNewComponent, { createSupportRequest: create });
    await fill(t);
    const c = t.fixture.componentInstance as unknown as { submit(): Promise<void> };
    const p1 = c.submit();
    void c.submit();
    void c.submit();
    expect(create).toHaveBeenCalledTimes(1);
    expect(create).toHaveBeenCalledWith(expect.objectContaining({ clientChannel: 'web', category: 'ERROR', title: 'Başlık', body: 'Açıklama', priority: 'NORMAL', route: '/destek/yeni' }));
    done({ value: { supportRequestId: 'new1' }, etag: '"e"', location: null });
    await p1;
    expect(t.nav).toHaveBeenCalledWith(['/destek', 'new1'], expect.objectContaining({ state: { created: true } }));
  });

  it('network failure: no retry, draft kept, submit stays blocked until an edit', async () => {
    const create = vi.fn().mockRejectedValue(new NetworkError());
    const t = await mount(SupportNewComponent, { createSupportRequest: create });
    await fill(t);
    const c = t.fixture.componentInstance as unknown as { submit(): Promise<void>; edit(p: object): void };
    await c.submit();
    t.fixture.detectChanges();
    expect(text(t.el)).toContain('Talebiniz oluşmuş olabilir');
    await c.submit();
    expect(create).toHaveBeenCalledTimes(1);
    c.edit({ title: 'Başlık 2' });
    await c.submit();
    expect(create).toHaveBeenCalledTimes(2);
  });

  it('429 shows a calm info message with minutes and keeps the draft', async () => {
    const t = await mount(SupportNewComponent, { createSupportRequest: vi.fn().mockRejectedValue(problem(429, 'RATE_LIMITED', 600)) });
    await fill(t);
    await (t.fixture.componentInstance as unknown as { submit(): Promise<void> }).submit();
    t.fixture.detectChanges();
    expect(text(t.el.querySelector('.alert-info'))).toContain('10 dakika sonra');
    expect((t.fixture.componentInstance as unknown as { draft(): { title: string } }).draft().title).toBe('Başlık');
  });

  it('shows local validation without a request', async () => {
    const create = vi.fn();
    const t = await mount(SupportNewComponent, { createSupportRequest: create });
    await (t.fixture.componentInstance as unknown as { submit(): Promise<void> }).submit();
    t.fixture.detectChanges();
    expect(text(t.el)).toContain('Bir tür seçin.');
    expect(create).not.toHaveBeenCalled();
  });
});

describe('SupportDetailComponent', () => {
  afterEach(() => vi.useRealTimers());
  const get = (d: object, etag = '"e1"') => vi.fn().mockResolvedValue({ value: d, etag });

  it('renders thread, banner, own composer; does not announce on first load', async () => {
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail({ messages: [msg(1, true), msg(2, false)] })) });
    expect(text(t.el)).toContain('Talebiniz alındı, destek ekibi bakacak.');
    expect(t.el.querySelectorAll('.sp-msg').length).toBe(2);
    expect(t.el.querySelector('#sp-reply')).not.toBeNull();
    expect(text(t.el.querySelector('[aria-live=polite]'))).toBe('');
  });

  it('Manager viewing another request has no composer; CLOSED has none either', async () => {
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail({ isOwn: false, requesterDisplayName: 'Veli' })) }, { permissions: ['Support.Submit', 'Support.ViewAll'] });
    expect(t.el.querySelector('#sp-reply')).toBeNull();
    expect(text(t.el)).toContain('yalnızca talep sahibi yanıt yazabilir');
    expect(text(t.el)).toContain('Talebi kapat');
    TestBed.resetTestingModule();
    const c = await mount(SupportDetailComponent, { getSupportRequest: get(detail({ status: 'CLOSED' })) });
    expect(c.el.querySelector('#sp-reply')).toBeNull();
    expect(text(c.el)).not.toContain('Talebi kapat');
    expect(text(c.el)).toContain('Yeni talep');
  });

  it('close after a reply uses the ETag from the reply response', async () => {
    const reply = vi.fn().mockResolvedValue({ value: detail({ messages: [msg(1, true), msg(2, true)] }), etag: '"e2"' });
    const close = vi.fn().mockResolvedValue({ value: detail({ status: 'CLOSED' }), etag: '"e3"' });
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail()), addSupportMessage: reply, closeSupportRequest: close });
    const c = t.fixture.componentInstance as unknown as { text: { set(v: string): void }; send(): Promise<void>; askClose(): void; confirmClose(): Promise<void> };
    c.text.set('merhaba');
    await c.send();
    expect(reply).toHaveBeenCalledWith('r1', { body: 'merhaba' });
    c.askClose();
    await c.confirmClose();
    expect(close).toHaveBeenCalledWith('r1', '"e2"');
    t.fixture.detectChanges();
    expect(text(t.el.querySelector('.sp-banner'))).toContain('Bu talep kapatıldı.');
  });

  it('a double click on send posts once', async () => {
    let done!: (v: unknown) => void;
    const reply = vi.fn().mockImplementation(() => new Promise((r) => { done = r; }));
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail()), addSupportMessage: reply });
    const c = t.fixture.componentInstance as unknown as { text: { set(v: string): void }; send(): Promise<void> };
    c.text.set('x');
    const p = c.send();
    void c.send();
    expect(reply).toHaveBeenCalledTimes(1);
    done({ value: detail(), etag: '"e2"' });
    await p;
  });

  it('409 STALE_VERSION on close refetches and warns; the dialog closes', async () => {
    const getFn = vi.fn().mockResolvedValue({ value: detail(), etag: '"e1"' });
    const close = vi.fn().mockRejectedValue(problem(409, 'STALE_VERSION'));
    const t = await mount(SupportDetailComponent, { getSupportRequest: getFn, closeSupportRequest: close });
    const c = t.fixture.componentInstance as unknown as { askClose(): void; confirmClose(): Promise<void> };
    c.askClose();
    await c.confirmClose();
    t.fixture.detectChanges();
    expect(getFn).toHaveBeenCalledTimes(2);
    expect(text(t.el)).toContain('Talep siz bakarken değişti.');
    expect(t.el.querySelector('[role=alertdialog]')).toBeNull();
  });

  it('reply on a closed request keeps the draft readable', async () => {
    const reply = vi.fn().mockRejectedValue(problem(409, 'INVALID_STATE_TRANSITION'));
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail()), addSupportMessage: reply });
    const c = t.fixture.componentInstance as unknown as { text: { set(v: string): void }; send(): Promise<void> };
    c.text.set('uzun yanıt');
    await c.send();
    t.fixture.detectChanges();
    expect(text(t.el)).toContain('Talep kapatılmış; yanıtınız gönderilmedi.');
    expect(text(t.el.querySelector('.sp-lost'))).toContain('uzun yanıt');
  });

  it('429 on reply shows minutes and keeps the text', async () => {
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail()), addSupportMessage: vi.fn().mockRejectedValue(problem(429, 'RATE_LIMITED', 90)) });
    const c = t.fixture.componentInstance as unknown as { text: { (): string; set(v: string): void }; send(): Promise<void> };
    c.text.set('x');
    await c.send();
    t.fixture.detectChanges();
    expect(text(t.el.querySelector('.alert-info'))).toContain('2 dakika sonra');
    expect(c.text()).toBe('x');
  });

  it('404 shows the neutral not-found state', async () => {
    const t = await mount(SupportDetailComponent, { getSupportRequest: vi.fn().mockRejectedValue(problem(404, 'NOT_FOUND')) });
    expect(text(t.el)).toContain('Talep bulunamadı.');
  });

  it('numeric id shows not-found without calling the API', async () => {
    const get = vi.fn();
    const t = await mount(SupportDetailComponent, { getSupportRequest: get }, { id: '4' });
    expect(text(t.el)).toContain('Talep bulunamadı.');
    expect(get).not.toHaveBeenCalled();
  });

  it('timeline ignores VIEWED and shows unknown types generically', async () => {
    const t = await mount(SupportDetailComponent, { getSupportRequest: get(detail({ events: [ev(1, 'VIEWED'), ev(2, 'NEW_THING')] })) });
    const lines = Array.from(t.el.querySelectorAll('.sp-timeline li')).map((l) => text(l));
    expect(lines.length).toBe(1);
    expect(lines[0]).toContain('Güncelleme');
  });

  it('a poll announces a new vendor message, a first load does not', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const getFn = vi.fn().mockResolvedValueOnce({ value: detail(), etag: '"e1"' })
      .mockResolvedValue({ value: detail({ messages: [msg(1, true), msg(2, false)] }), etag: '"e2"' });
    const t = await mount(SupportDetailComponent, { getSupportRequest: getFn });
    expect(text(t.el.querySelector('[aria-live=polite]'))).toBe('');
    await vi.advanceTimersByTimeAsync(20_000);
    await t.flush();
    expect(text(t.el.querySelector('[aria-live=polite]'))).toContain('Destek ekibinden yeni yanıt: m2');
  });
});

describe('SupportActionsComponent', () => {
  const row = (id: number, type = 'STATUS_CHANGED') => ({ eventId: id, supportRequestId: 'r1', number: 12, title: 'Stok', eventType: type, fromStatus: 'OPEN', toStatus: 'RESOLVED', actorRealm: 'PLATFORM', actorDisplayName: 'Ayşe', traceId: null, occurredAt: '2026-11-27T10:00:00Z' });
  it('lists actions, hides VIEWED and pages by cursor', async () => {
    const list = vi.fn().mockResolvedValueOnce({ items: [row(1), row(2, 'VIEWED')], nextCursor: 'c1' }).mockResolvedValueOnce({ items: [row(3)], nextCursor: null });
    const t = await mount(SupportActionsComponent, { listSupportActions: list }, { permissions: ['Support.Submit', 'Support.ViewAll'] });
    expect(t.el.querySelectorAll('tbody tr').length).toBe(1);
    t.btn('Daha eski kayıtlar')!.click();
    await t.flush();
    expect(list).toHaveBeenLastCalledWith({ pageSize: 25, cursor: 'c1' });
    expect(t.el.querySelectorAll('tbody tr').length).toBe(2);
    expect(t.btn('Daha eski kayıtlar')).toBeUndefined();
  });
  it('without ViewAll shows the notice and sends no request', async () => {
    const list = vi.fn();
    const t = await mount(SupportActionsComponent, { listSupportActions: list });
    expect(text(t.el)).toContain('Bu sayfa için yetkiniz yok.');
    expect(list).not.toHaveBeenCalled();
  });
});

describe('SupportDetailComponent races and lifecycle', () => {
  afterEach(() => { vi.useRealTimers(); Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' }); });
  const fake = () => vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });

  it('a poll that started before a send cannot revert the state or the ETag', async () => {
    fake();
    let latePoll!: (v: unknown) => void;
    const getFn = vi.fn().mockResolvedValueOnce({ value: detail(), etag: '"e1"' }).mockImplementationOnce(() => new Promise((r) => { latePoll = r; }));
    const reply = vi.fn().mockResolvedValue({ value: detail({ messages: [msg(1, true), msg(2, true)] }), etag: '"e2"' });
    const close = vi.fn().mockResolvedValue({ value: detail({ status: 'CLOSED' }), etag: '"e3"' });
    const t = await mount(SupportDetailComponent, { getSupportRequest: getFn, addSupportMessage: reply, closeSupportRequest: close });
    await vi.advanceTimersByTimeAsync(20_000); // poll starts and hangs
    const c = t.fixture.componentInstance as unknown as { text: { set(v: string): void }; send(): Promise<void>; askClose(): void; confirmClose(): Promise<void> };
    c.text.set('hi');
    await c.send();
    latePoll({ value: detail(), etag: '"e1"' }); // old response arrives after the reply
    await vi.advanceTimersByTimeAsync(0);
    t.fixture.detectChanges();
    expect(t.el.querySelectorAll('.sp-msg').length).toBe(2);
    c.askClose();
    await c.confirmClose();
    expect(close).toHaveBeenCalledWith('r1', '"e2"');
  });

  it('a poll never overwrites text typed but not sent', async () => {
    fake();
    const getFn = vi.fn().mockResolvedValueOnce({ value: detail(), etag: '"e1"' }).mockResolvedValue({ value: detail({ messages: [msg(1, true), msg(2, false)] }), etag: '"e2"' });
    const t = await mount(SupportDetailComponent, { getSupportRequest: getFn });
    const c = t.fixture.componentInstance as unknown as { text: { (): string; set(v: string): void } };
    c.text.set('yarım yanıt');
    await vi.advanceTimersByTimeAsync(20_000);
    t.fixture.detectChanges();
    expect(t.el.querySelectorAll('.sp-msg').length).toBe(2);
    expect(c.text()).toBe('yarım yanıt');
  });

  it('polling pauses while hidden and stops after destroy', async () => {
    fake();
    const getFn = vi.fn().mockResolvedValue({ value: detail(), etag: '"e1"' });
    const t = await mount(SupportDetailComponent, { getSupportRequest: getFn });
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' });
    await vi.advanceTimersByTimeAsync(20_000);
    expect(getFn).toHaveBeenCalledTimes(1);
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' });
    await vi.advanceTimersByTimeAsync(20_000);
    expect(getFn).toHaveBeenCalledTimes(2);
    t.fixture.destroy();
    await vi.advanceTimersByTimeAsync(120_000);
    expect(getFn).toHaveBeenCalledTimes(2);
  });

  it('no overlapping polls: a visibility refresh while a GET is in flight is skipped', async () => {
    fake();
    let late!: (v: unknown) => void;
    const getFn = vi.fn().mockResolvedValueOnce({ value: detail(), etag: '"e1"' }).mockImplementationOnce(() => new Promise((r) => { late = r; }));
    const t = await mount(SupportDetailComponent, { getSupportRequest: getFn });
    await vi.advanceTimersByTimeAsync(20_000);
    document.dispatchEvent(new Event('visibilitychange'));
    expect(getFn).toHaveBeenCalledTimes(2);
    late({ value: detail(), etag: '"e1"' });
    await t.flush();
  });

  it('Ctrl+Enter sends the reply', async () => {
    const reply = vi.fn().mockResolvedValue({ value: detail(), etag: '"e2"' });
    const t = await mount(SupportDetailComponent, { getSupportRequest: vi.fn().mockResolvedValue({ value: detail(), etag: '"e1"' }), addSupportMessage: reply });
    const ta = t.el.querySelector('#sp-reply') as HTMLTextAreaElement;
    ta.value = 'merhaba';
    ta.dispatchEvent(new Event('input'));
    ta.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true }));
    await t.flush();
    expect(reply).toHaveBeenCalledWith('r1', { body: 'merhaba' });
  });

  it('404 on close shows the not-found message', async () => {
    const t = await mount(SupportDetailComponent, { getSupportRequest: vi.fn().mockResolvedValue({ value: detail(), etag: '"e1"' }), closeSupportRequest: vi.fn().mockRejectedValue(problem(404, 'NOT_FOUND')) });
    const c = t.fixture.componentInstance as unknown as { askClose(): void; confirmClose(): Promise<void> };
    c.askClose();
    await c.confirmClose();
    t.fixture.detectChanges();
    expect(text(t.el)).toContain('Talep bulunamadı.');
  });
});

describe('create with an unreadable response', () => {
  it('InvalidResponseError locks resubmit like a network failure', async () => {
    sessionStorage.clear();
    const create = vi.fn().mockRejectedValue(new InvalidResponseError(201));
    const t = await mount(SupportNewComponent, { createSupportRequest: create });
    const c = t.fixture.componentInstance as unknown as { submit(): Promise<void>; edit(p: object): void };
    c.edit({ category: 'ERROR', title: 'a', body: 'b' });
    await c.submit();
    await c.submit();
    t.fixture.detectChanges();
    expect(create).toHaveBeenCalledTimes(1);
    expect(text(t.el)).toContain('Talebiniz oluşmuş olabilir');
  });
});

describe('actor text and log order', () => {
  it('own request: a company actor with the requester name reads Siz; others keep their name; platform is Destek', () => {
    const own = { requesterDisplayName: 'Demo Kullanıcı' };
    expect(actorText({ actorRealm: 'COMPANY', actorDisplayName: 'Demo Kullanıcı' }, own)).toBe('Siz');
    expect(actorText({ actorRealm: 'COMPANY', actorDisplayName: 'Müdür' }, own)).toBe('Müdür');
    expect(actorText({ actorRealm: 'COMPANY', actorDisplayName: 'Demo Kullanıcı' }, null)).toBe('Demo Kullanıcı');
    expect(actorText({ actorRealm: 'PLATFORM', actorDisplayName: 'Ayşe' }, own)).toBe('Destek: Ayşe');
  });
  it('dates use the store time zone', () => {
    expect(when('2026-11-27T21:30:00Z')).toContain('28 Kas 2026'); // 00:30 in Istanbul
  });
  it('the log keeps server order across pages and drops a repeated event', async () => {
    const r = (id: number, at: string) => ({ eventId: id, supportRequestId: 'r1', number: 1, title: 'T', eventType: 'CLOSED', fromStatus: null, toStatus: null, actorRealm: 'PLATFORM', actorDisplayName: 'A', traceId: null, occurredAt: at });
    const list = vi.fn().mockResolvedValueOnce({ items: [r(5, '2026-11-27T10:00:00Z'), r(4, '2026-11-27T09:00:00Z')], nextCursor: 'c' })
      .mockResolvedValueOnce({ items: [r(4, '2026-11-27T09:00:00Z'), r(3, '2026-11-26T09:00:00Z')], nextCursor: null });
    const t = await mount(SupportActionsComponent, { listSupportActions: list }, { permissions: ['Support.Submit', 'Support.ViewAll'] });
    t.btn('Daha eski kayıtlar')!.click();
    await t.flush();
    const dates = Array.from(t.el.querySelectorAll('tbody tr td:first-child')).map((c) => text(c));
    expect(dates.length).toBe(3);
    expect(dates[0]).toContain('27 Kas');
    expect(dates[2]).toContain('26 Kas');
  });
});
