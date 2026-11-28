import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { ApiClient, ApiError, NetworkError } from '@yapi/shared-client';
import { of } from 'rxjs';
import { ConnectivityService } from '../core/connectivity';
import { permissionGuard } from '../core/permission.guard';
import { SessionService } from '../core/session.service';
import { isPushedRoute } from '../shell/nav-items';
import { SupportCreateComponent } from './support-create';
import { SupportDetailComponent } from './support-detail';
import { SupportListComponent } from './support-list';
import { eventText, retryMinutes, statusSentence, visibleEvents } from './support';

// Fakes only (mocked ApiClient): NOT device/simulator verification.
const err = (status: number, code = 'X', retry?: number) => new ApiError(status, { code } as never, retry);
const detail = (over: Record<string, unknown> = {}) => ({
  supportRequestId: 'id-1', number: 12, category: 'ERROR', priority: 'NORMAL', title: 'Ekran donuyor', status: 'OPEN', requesterDisplayName: 'Ali', isOwn: true,
  createdAt: '2026-11-28T10:00:00Z', updatedAt: '2026-11-28T10:00:00Z', etag: '"e1"', clientChannel: 'mobile', appVersion: '0.1.0', route: '/destek/yeni', lastTraceId: null,
  messages: [{ messageId: 1, authorRealm: 'COMPANY', authorDisplayName: 'Ali', isOwn: true, body: 'Merhaba', createdAt: '2026-11-28T10:00:00Z' }],
  events: [{ eventId: 1, eventType: 'VIEWED', fromStatus: null, toStatus: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ajan', traceId: null, occurredAt: '2026-11-28T10:01:00Z' },
    { eventId: 2, eventType: 'WEIRD', fromStatus: null, toStatus: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ajan', traceId: null, occurredAt: '2026-11-28T10:02:00Z' }],
  ...over,
});
const ok = (value: unknown, etag = '"e1"') => ({ value, etag });
const offline = signal(false);

async function setup<T>(component: new () => T, api: Record<string, unknown>, perms = ['Support.Submit']) {
  offline.set(false);
  TestBed.configureTestingModule({
    imports: [component as never],
    providers: [
      provideRouter([]),
      { provide: ApiClient, useValue: api },
      { provide: ConnectivityService, useValue: { offline: offline.asReadonly() } },
      { provide: SessionService, useValue: { currentUser: () => ({ userId: 'u', permissions: perms }), expire: vi.fn() } },
      { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id: 'id-1' })) } },
    ],
  });
  const f = TestBed.createComponent(component as never) as never as import('@angular/core/testing').ComponentFixture<T>;
  const el = f.nativeElement as HTMLElement;
  const settle = async () => { f.detectChanges(); await f.whenStable(); await new Promise((r) => setTimeout(r)); f.detectChanges(); };
  await settle();
  const btn = (label: string) => [...el.querySelectorAll('button, a')].find((b) => b.textContent?.trim().includes(label)) as HTMLButtonElement | undefined;
  const click = async (label: string) => { btn(label)!.click(); await settle(); };
  const type = async (sel: string, v: string) => { const i = el.querySelector(sel) as HTMLInputElement; i.value = v; i.dispatchEvent(new Event('input')); await settle(); };
  return { el, settle, btn, click, type, f };
}

describe('P6 helpers', () => {
  it('hides VIEWED, names unknown events "Güncelleme", rounds Retry-After up to minutes', () => {
    const ev = detail().events as never[];
    expect(visibleEvents(ev)).toHaveLength(1);
    expect(eventText(ev[1])).toBe('Güncelleme');
    expect([retryMinutes(1), retryMinutes(61), retryMinutes(undefined)]).toEqual([1, 2, 1]);
    expect(statusSentence('WAITING_ON_CUSTOMER', false)).toContain('Talep sahibinden');
  });
  it('support routes are pushed (no dock); guard sends users without Support.Submit home', () => {
    expect(['/destek', '/destek/yeni', '/destek/abc'].every(isPushedRoute)).toBe(true);
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: SessionService, useValue: { currentUser: () => ({ permissions: [] }) } }] });
    const r = TestBed.runInInjectionContext(() => permissionGuard('Support.Submit')({} as never, {} as never));
    expect(String(r)).toContain('/ana');
  });
});

describe('P6 create', () => {
  const fill = async (t: Awaited<ReturnType<typeof setup>>) => {
    await t.click('Hata bildirimi');
    await t.type('#s-title', 'Başlık');
    await t.type('#s-body', 'Açıklama');
  };

  it('is disabled until valid; double tap sends one request with channel mobile, version and route template', async () => {
    let resolve!: (v: unknown) => void;
    const create = vi.fn().mockReturnValue(new Promise((r) => (resolve = r)));
    const t = await setup(SupportCreateComponent, { createSupportRequest: create });
    expect(t.btn('Talebi gönder')!.disabled).toBe(true);
    await fill(t);
    const b = t.btn('Talebi gönder')!;
    expect(b.disabled).toBe(false);
    b.click(); b.click();
    await t.settle();
    expect(create).toHaveBeenCalledTimes(1);
    expect(create.mock.calls[0][0]).toMatchObject({ category: 'ERROR', priority: 'NORMAL', clientChannel: 'mobile', appVersion: '0.1.0', route: '/destek/yeni', title: 'Başlık', body: 'Açıklama' });
    resolve({ value: detail(), etag: '"e1"', location: null });
    await t.settle();
  });

  it('network error: "may exist" message, no resend, button wakes only after an edit', async () => {
    const create = vi.fn().mockRejectedValue(new NetworkError());
    const t = await setup(SupportCreateComponent, { createSupportRequest: create });
    await fill(t);
    await t.click('Talebi gönder');
    expect(t.el.textContent).toContain('oluşmuş olabilir');
    expect(t.el.querySelector('a[href="/destek"].txtbtn')).not.toBeNull();
    expect(t.btn('Talebi gönder')!.disabled).toBe(true);
    await t.type('#s-title', 'Başlık 2');
    expect(t.btn('Talebi gönder')!.disabled).toBe(false);
    expect(create).toHaveBeenCalledTimes(1);
  });

  it('429 shows minutes in an info banner and keeps the draft; offline disables send', async () => {
    const t = await setup(SupportCreateComponent, { createSupportRequest: vi.fn().mockRejectedValue(err(429, 'RATE_LIMITED', 125)) });
    await fill(t);
    await t.click('Talebi gönder');
    expect(t.el.textContent).toContain('3 dakika sonra');
    expect(t.el.querySelector('.banner-info')).not.toBeNull();
    expect((t.el.querySelector('#s-title') as HTMLInputElement).value).toBe('Başlık');
    offline.set(true);
    await t.settle();
    expect(t.btn('Talebi gönder')!.disabled).toBe(true);
  });
});

describe('P6 detail', () => {
  it('reply stores the new ETag and the close uses it; VIEWED stays hidden', async () => {
    const get = vi.fn().mockResolvedValue(ok(detail(), '"e1"'));
    const add = vi.fn().mockResolvedValue(ok(detail({ messages: [...detail().messages, { messageId: 2, authorRealm: 'COMPANY', authorDisplayName: 'Ali', isOwn: true, body: 'Yeni', createdAt: '2026-11-28T10:05:00Z' }] }), '"e2"'));
    const close = vi.fn().mockResolvedValue(ok(detail({ status: 'CLOSED' }), '"e3"'));
    const t = await setup(SupportDetailComponent, { getSupportRequest: get, addSupportMessage: add, closeSupportRequest: close });
    await t.type('#reply', ' Yeni ');
    await t.click('Gönder');
    expect(add).toHaveBeenCalledWith('id-1', { body: 'Yeni' });
    await t.click('Kapat');
    expect(t.el.textContent).toContain('Talep kapatılsın mı?');
    await t.click('Talebi kapat');
    expect(close).toHaveBeenCalledWith('id-1', '"e2"');
    expect(t.el.textContent).not.toContain('VIEWED');
    expect(t.el.querySelector('#reply')).toBeNull(); // CLOSED: no composer
    expect(t.btn('Kapat')).toBeUndefined();
  });

  it('close 409 STALE_VERSION reloads and warns; manager on another user\'s request has Kapat but no composer', async () => {
    const get = vi.fn().mockResolvedValue(ok(detail({ isOwn: false }), '"e5"'));
    const close = vi.fn().mockRejectedValue(err(409, 'STALE_VERSION'));
    const t = await setup(SupportDetailComponent, { getSupportRequest: get, closeSupportRequest: close }, ['Support.Submit', 'Support.ViewAll']);
    expect(t.el.querySelector('#reply')).toBeNull();
    expect(t.el.textContent).toContain('yalnızca talep sahibi');
    await t.click('Kapat');
    await t.click('Talebi kapat');
    expect(get).toHaveBeenCalledTimes(2);
    expect(t.el.textContent).toContain('Talep siz bakarken değişti');
  });

  it('404 shows the not-found state; reply network error keeps the text and never resends; offline disables Gönder and Kapat', async () => {
    const nf = await setup(SupportDetailComponent, { getSupportRequest: vi.fn().mockRejectedValue(err(404, 'NOT_FOUND')) });
    expect(nf.el.textContent).toContain('Talep bulunamadı.');
    TestBed.resetTestingModule();
    const add = vi.fn().mockRejectedValue(new NetworkError());
    const t = await setup(SupportDetailComponent, { getSupportRequest: vi.fn().mockResolvedValue(ok(detail())), addSupportMessage: add });
    await t.type('#reply', 'Metin');
    await t.click('Gönder');
    expect(t.el.textContent).toContain('kaydedilmiş olabilir');
    expect((t.el.querySelector('#reply') as HTMLTextAreaElement).value).toBe('Metin');
    expect(add).toHaveBeenCalledTimes(1);
    offline.set(true);
    await t.settle();
    expect(t.btn('Gönder')!.disabled).toBe(true);
    expect((t.el.querySelector('#close-open') as HTMLButtonElement).disabled).toBe(true);
  });

  it.each([[412, 'X'], [428, 'PRECONDITION_REQUIRED']])('close %i is treated like a stale version: reload and warn', async (status, code) => {
    const get = vi.fn().mockResolvedValue(ok(detail()));
    const t = await setup(SupportDetailComponent, { getSupportRequest: get, closeSupportRequest: vi.fn().mockRejectedValue(err(status, code)) });
    await t.click('Kapat');
    await t.click('Talebi kapat');
    expect(get).toHaveBeenCalledTimes(2);
    expect(t.el.textContent).toContain('Talep siz bakarken değişti');
  });

  it('close after a failed reply uses the ETag of the refetch', async () => {
    const get = vi.fn().mockResolvedValueOnce(ok(detail(), '"e1"')).mockResolvedValue(ok(detail(), '"e7"'));
    const close = vi.fn().mockResolvedValue(ok(detail({ status: 'CLOSED' }), '"e8"'));
    const t = await setup(SupportDetailComponent, { getSupportRequest: get, addSupportMessage: vi.fn().mockRejectedValue(new NetworkError()), closeSupportRequest: close });
    await t.type('#reply', 'x');
    await t.click('Gönder');
    await t.click('Kapat');
    await t.click('Talebi kapat');
    expect(close).toHaveBeenCalledWith('id-1', '"e7"');
  });

  it('a poll GET that finishes after a reply does not overwrite the newer ETag', async () => {
    let late!: (v: unknown) => void;
    const get = vi.fn().mockResolvedValueOnce(ok(detail(), '"e1"')).mockReturnValueOnce(new Promise((r) => (late = r)));
    const add = vi.fn().mockResolvedValue(ok(detail(), '"e2"'));
    const close = vi.fn().mockResolvedValue(ok(detail({ status: 'CLOSED' }), '"e3"'));
    const t = await setup(SupportDetailComponent, { getSupportRequest: get, addSupportMessage: add, closeSupportRequest: close });
    const c = t.f.componentInstance as unknown as { ionViewDidEnter(): void; ionViewWillLeave(): void };
    c.ionViewDidEnter(); // first entry: no fetch
    c.ionViewDidEnter(); // re-entry: poll GET starts and stays pending
    await t.settle();
    expect(get).toHaveBeenCalledTimes(2);
    await t.type('#reply', 'x');
    await t.click('Gönder');
    late(ok(detail(), '"e1"')); // older response lands after the reply
    await t.settle();
    await t.click('Kapat');
    await t.click('Talebi kapat');
    expect(close).toHaveBeenCalledWith('id-1', '"e2"');
    c.ionViewWillLeave();
  });

  it('polling runs every 20 s while active, stops on leave, and stops for good after a 404', async () => {
    const get = vi.fn().mockResolvedValue(ok(detail()));
    const t = await setup(SupportDetailComponent, { getSupportRequest: get });
    const c = t.f.componentInstance as unknown as { ionViewDidEnter(): void; ionViewWillLeave(): void };
    vi.useFakeTimers();
    try {
      c.ionViewDidEnter();
      await vi.advanceTimersByTimeAsync(20_000);
      expect(get).toHaveBeenCalledTimes(2);
      c.ionViewWillLeave();
      await vi.advanceTimersByTimeAsync(120_000);
      expect(get).toHaveBeenCalledTimes(2);
      get.mockRejectedValue(err(404, 'NOT_FOUND'));
      c.ionViewDidEnter();
      await vi.advanceTimersByTimeAsync(20_000);
      const n = get.mock.calls.length;
      await vi.advanceTimersByTimeAsync(120_000);
      expect(get.mock.calls.length).toBe(n);
    } finally {
      c.ionViewWillLeave();
      vi.useRealTimers();
    }
    t.f.detectChanges();
    expect(t.el.textContent).toContain('Talep bulunamadı.');
  });

  it('shows the vendor name with a Destek tag', async () => {
    const msgs = [{ messageId: 3, authorRealm: 'PLATFORM', authorDisplayName: 'Ayşe (Destek)', isOwn: false, body: 'Bakıyoruz', createdAt: '2026-11-28T10:03:00Z' }];
    const t = await setup(SupportDetailComponent, { getSupportRequest: vi.fn().mockResolvedValue(ok(detail({ messages: msgs, status: 'WAITING_ON_CUSTOMER' }))) });
    expect(t.el.querySelector('.bub.vendor .web-tag')?.textContent).toBe('Destek');
    expect(t.el.textContent).toContain('Ayşe (Destek)');
    expect(t.el.textContent).toContain('Yanıtınız bekleniyor');
  });
});

describe('P6 list', () => {
  const page = (items: unknown[] = [detail()], totalCount = items.length) => ({ items, totalCount, page: 1, pageSize: 20 });

  it('scope toggle only with Support.ViewAll; empty and filter-empty states', async () => {
    const list = vi.fn().mockResolvedValue(page([]));
    const own = await setup(SupportListComponent, { listSupportRequests: list });
    expect(own.el.querySelector('.seg')).toBeNull();
    expect(own.el.textContent).toContain('Henüz destek talebiniz yok.');
    TestBed.resetTestingModule();
    const mgr = await setup(SupportListComponent, { listSupportRequests: list }, ['Support.Submit', 'Support.ViewAll']);
    expect(mgr.el.querySelector('.seg')).not.toBeNull();
    await mgr.click('İşlemde');
    expect(list).toHaveBeenLastCalledWith({ page: 1, pageSize: 20, status: 'IN_PROGRESS', scope: 'own' });
    expect(mgr.el.textContent).toContain('Bu durumda talep yok.');
  });

  it('403 on scope=all falls back to own and hides the toggle; shows a row with number and High tag', async () => {
    const list = vi.fn().mockResolvedValueOnce(page([])).mockRejectedValueOnce(err(403, 'FORBIDDEN')).mockResolvedValue(page([detail({ priority: 'HIGH' })]));
    const t = await setup(SupportListComponent, { listSupportRequests: list }, ['Support.Submit', 'Support.ViewAll']);
    await t.click('Tümü');
    expect(list).toHaveBeenLastCalledWith({ page: 1, pageSize: 20, scope: 'own' });
    expect(t.el.querySelector('.seg')).toBeNull();
    expect(t.el.textContent).toContain('#12');
    expect(t.el.textContent).toContain('Yüksek');
  });
});
