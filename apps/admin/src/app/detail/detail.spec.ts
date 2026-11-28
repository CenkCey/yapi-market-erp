import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { Session } from '../core/session';
import { ID, flush, fakeFetch, json, problem, sampleDetail, testProviders, type Call } from '../core/helpers';
import type { SupportRequestDetail } from '../core/types';
import { DetailComponent } from './detail';

/** Tiny stateful fake server; `overrides` can answer a write with a problem. */
function setup(initial: SupportRequestDetail = sampleDetail(), overrides: (c: Call, s: { d: SupportRequestDetail; n: number }) => Response | Promise<Response> | null = () => null) {
  const s = { d: initial, n: 1 };
  const f = fakeFetch((c) => {
    const o = overrides(c, s);
    if (o) return o;
    if (c.method === 'POST') {
      s.n++;
      if (c.url.endsWith('/messages'))
        s.d = { ...s.d, messages: [...s.d.messages, { messageId: 100 + s.n, authorRealm: 'PLATFORM', authorDisplayName: 'Ben', isOwn: true, body: (c.body as { body: string }).body, createdAt: '2026-11-21T10:00:00Z' }] };
      if (c.url.endsWith('/status')) s.d = { ...s.d, status: (c.body as { status: string }).status };
      if (c.url.endsWith('/priority')) s.d = { ...s.d, priority: (c.body as { priority: string }).priority };
    }
    return json(c.method === 'POST' && c.url.endsWith('/messages') ? 201 : 200, s.d, { ETag: `"v${s.n}"` });
  });
  TestBed.configureTestingModule({
    imports: [DetailComponent],
    providers: [provideRouter([]), ...testProviders(f.fetch), { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: ID }) } } }],
  });
  const fixture = TestBed.createComponent(DetailComponent);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const btn = (text: string) => [...el.querySelectorAll('button')].find((b) => b.textContent?.trim().includes(text)) as HTMLButtonElement | undefined;
  const reply = async (text: string, follow = '') => {
    const ta = el.querySelector<HTMLTextAreaElement>('#reply')!;
    ta.value = text;
    ta.dispatchEvent(new Event('input'));
    if (follow) {
      const sel = el.querySelector<HTMLSelectElement>('#follow')!;
      sel.value = follow;
      sel.dispatchEvent(new Event('change'));
    }
    fixture.detectChanges();
    btn('Gönder')!.click();
    await flush(fixture);
  };
  return { fixture, el, btn, reply, calls: f.calls, s };
}

describe('DetailComponent', () => {
  it('renders the requester as display name and roles only, with no ids or user names', async () => {
    const { fixture, el } = setup();
    await flush(fixture);
    expect(el.textContent).toContain('Ayşe Demir');
    expect(el.textContent).toContain('Manager');
    expect(el.querySelector('h1')!.textContent).toBe('Rapor açılmıyor');
    expect(el.innerHTML).not.toContain(ID); // supportRequestId lives in the URL, never in the DOM text
    expect(el.innerHTML).not.toMatch(/[\w.]+@[\w.]+/);
  });

  it('renders message text as plain text without auto-links', async () => {
    const { fixture, el } = setup();
    await flush(fixture);
    expect(el.querySelector('.bubble .body')!.textContent).toBe('Merhaba https://evil.example/x');
    expect(el.querySelector('.bubble a')).toBeNull();
  });

  it('ignores VIEWED, hides CREATED and shows unknown event types generically', async () => {
    const d = sampleDetail();
    d.events.push(
      { eventId: 2, eventType: 'VIEWED', fromStatus: null, toStatus: null, fromPriority: null, toPriority: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ben', traceId: null, occurredAt: '2026-11-20T11:00:00Z' },
      { eventId: 3, eventType: 'FUTURE_THING', fromStatus: null, toStatus: null, fromPriority: null, toPriority: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ben', traceId: null, occurredAt: '2026-11-20T12:00:00Z' },
    );
    const { fixture, el } = setup(d);
    await flush(fixture);
    const lines = [...el.querySelectorAll('.thread .evt')].map((e) => e.textContent);
    expect(lines).toHaveLength(1);
    expect(lines[0]).toContain('Güncelleme');
  });

  it('offers exactly the allowed status buttons for the current status', async () => {
    const { fixture, btn } = setup(sampleDetail({ status: 'RESOLVED' }));
    await flush(fixture);
    expect(btn('Yeniden işleme al')).toBeDefined();
    expect(btn('Çözüldü yap')).toBeUndefined();
    expect(btn('İşleme al')).toBeUndefined();
  });

  it('a CLOSED request has no composer and no actions', async () => {
    const { fixture, el } = setup(sampleDetail({ status: 'CLOSED' }));
    await flush(fixture);
    expect(el.querySelector('#reply')).toBeNull();
    expect(el.textContent).toContain('Bu talep kapalı. Değişiklik yapılamaz.');
    expect(el.querySelector('.seg-control')).toBeNull();
  });

  it('changeStatus sends the held ETag and replaces state and ETag from the response', async () => {
    const { fixture, el, btn, calls } = setup();
    await flush(fixture);
    btn('İşleme al')!.click();
    await flush(fixture);
    const post = calls.find((c) => c.method === 'POST')!;
    expect(post.headers['If-Match']).toBe('"v1"');
    expect(post.body).toEqual({ status: 'IN_PROGRESS' });
    expect(el.textContent).toContain('Durum: İşlemde olarak güncellendi.');
    expect(btn('Yeniden işleme al')).toBeUndefined();
    expect(btn('Çözüldü yap')).toBeDefined();
  });

  it('uses the ETag of the reply response for the follow-up changeStatus', async () => {
    const { fixture, reply, calls } = setup();
    await flush(fixture);
    await reply('Çözüm gönderdim', 'WAITING_ON_CUSTOMER');
    const posts = calls.filter((c) => c.method === 'POST');
    expect(posts[0].url).toMatch(/messages$/);
    expect(posts[0].headers['If-Match']).toBeUndefined();
    expect(posts[1].url).toMatch(/status$/);
    expect(posts[1].headers['If-Match']).toBe('"v2"');
  });

  it('keeps the reply and tells the agent when the follow-up status fails', async () => {
    const { fixture, el, reply } = setup(sampleDetail(), (c) => (c.url.endsWith('/status') ? problem(409, 'STALE_VERSION') : null));
    await flush(fixture);
    await reply('Merhaba', 'RESOLVED');
    expect(el.querySelector('[role="alert"]')!.textContent).toContain('Yanıtınız gönderildi, ancak durum değiştirilemedi');
    expect(el.textContent).toContain('Merhaba');
  });

  it('409 STALE_VERSION refetches, shows the diff and does not auto-retry', async () => {
    let stale = true;
    const { fixture, el, btn, calls, s } = setup(sampleDetail(), (c, st) => {
      if (c.url.endsWith('/status') && stale) {
        stale = false;
        st.d = { ...st.d, messages: [...st.d.messages, { messageId: 9, authorRealm: 'COMPANY', authorDisplayName: 'Ayşe Demir', isOwn: false, body: 'yeni', createdAt: '2026-11-21T09:00:00Z' }] };
        st.n++;
        return problem(409, 'STALE_VERSION');
      }
      return null;
    });
    await flush(fixture);
    btn('Çözüldü yap')!.click();
    await flush(fixture);
    const alertText = el.querySelector('[role="alert"]')!.textContent!;
    expect(alertText).toContain('Talep siz bakarken değişti');
    expect(alertText).toContain('1 yeni müşteri mesajı');
    expect(calls.filter((c) => c.url.endsWith('/status'))).toHaveLength(1); // never auto-retried
    expect(s.d.status).toBe('OPEN');
    // The ghost button re-sends once with the NEW etag.
    btn('Yine de')!.click();
    await flush(fixture);
    const sends = calls.filter((c) => c.url.endsWith('/status'));
    expect(sends).toHaveLength(2);
    expect(sends[1].headers['If-Match']).toBe('"v2"');
  });

  it('409 INVALID_STATE_TRANSITION after the customer closed removes the actions', async () => {
    const { fixture, el, btn } = setup(sampleDetail(), (c, st) => {
      if (c.url.endsWith('/status')) {
        st.d = { ...st.d, status: 'CLOSED' };
        return problem(409, 'INVALID_STATE_TRANSITION');
      }
      return null;
    });
    await flush(fixture);
    btn('Çözüldü yap')!.click();
    await flush(fixture);
    expect(el.textContent).toContain('Bu işlem artık yapılamaz (talep Kapalı)');
    expect(el.querySelector('#reply')).toBeNull();
  });

  it('428 triggers one silent refetch and a single retry', async () => {
    let first = true;
    const { fixture, btn, calls } = setup(sampleDetail(), (c) => {
      if (c.url.endsWith('/status') && first) {
        first = false;
        return problem(428, 'PRECONDITION_REQUIRED');
      }
      return null;
    });
    await flush(fixture);
    btn('Çözüldü yap')!.click();
    await flush(fixture);
    expect(calls.filter((c) => c.method === 'GET')).toHaveLength(2);
    expect(calls.filter((c) => c.url.endsWith('/status'))).toHaveLength(2);
  });

  it('reply on a request the customer just closed moves the text into a read-only block', async () => {
    const { fixture, el, reply } = setup(sampleDetail(), (c, st) => {
      if (c.url.endsWith('/messages')) {
        st.d = { ...st.d, status: 'CLOSED' };
        return problem(409, 'INVALID_STATE_TRANSITION');
      }
      return null;
    });
    await flush(fixture);
    await reply('Geç kaldım');
    expect(el.textContent).toContain('Müşteri talebi kapattı. Yanıtınız gönderilmedi.');
    expect(el.querySelector('.lost-draft')!.textContent).toContain('Geç kaldım');
    expect(el.querySelector('#reply')).toBeNull();
  });

  it('priority change sends If-Match; the current priority is not actionable', async () => {
    const { fixture, el, btn, calls } = setup();
    await flush(fixture);
    btn('Normal')!.click(); // current: no call
    btn('Yüksek')!.click();
    await flush(fixture);
    const posts = calls.filter((c) => c.method === 'POST');
    expect(posts).toHaveLength(1);
    expect(posts[0].body).toEqual({ priority: 'HIGH' });
    expect(posts[0].headers['If-Match']).toBe('"v1"');
    expect(el.textContent).toContain('Öncelik: Yüksek.');
  });

  it('shows a not-found state for a 404', async () => {
    const { fixture, el } = setup(sampleDetail(), () => problem(404, 'NOT_FOUND'));
    await flush(fixture);
    expect(el.textContent).toContain('Talep bulunamadı.');
  });
  it('discards a poll response that started before a write response (no stale body or ETag)', async () => {
    let hold = false;
    let release!: (r: Response) => void;
    const { fixture, el, btn, calls } = setup(sampleDetail(), (c) => {
      if (hold && c.method === 'GET') {
        hold = false;
        return new Promise<Response>((r) => (release = r));
      }
      return null;
    });
    await flush(fixture);
    hold = true;
    const poll = (fixture.componentInstance as unknown as { poll(): Promise<void> }).poll();
    btn('İşleme al')!.click();
    await flush(fixture);
    release(json(200, sampleDetail(), { ETag: '"v1"' })); // older state arrives after the write
    await poll;
    await flush(fixture);
    expect(el.textContent).toContain('Durum: İşlemde');
    expect(btn('Yeniden işleme al')).toBeUndefined();
    btn('Çözüldü yap')!.click();
    await flush(fixture);
    expect(calls.filter((c) => c.url.endsWith('/status')).at(-1)!.headers['If-Match']).toBe('"v2"');
  });

  it('a 401 on a write clears the session and redirects to login', async () => {
    const { fixture, btn } = setup(sampleDetail(), (c) => (c.url.endsWith('/status') ? problem(401, 'UNAUTHENTICATED') : null));
    const session = TestBed.inject(Session);
    session.user.set({ userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: true });
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await flush(fixture);
    btn('Çözüldü yap')!.click();
    await flush(fixture);
    expect(session.user()).toBeNull();
    expect(session.expired()).toBe(true);
    expect(nav).toHaveBeenCalledWith(['/giris'], expect.anything());
  });

  it('stops the poll timer and the visibility listener on destroy', async () => {
    const clear = vi.spyOn(globalThis, 'clearInterval');
    const remove = vi.spyOn(document, 'removeEventListener');
    const { fixture } = setup();
    await flush(fixture);
    fixture.destroy();
    expect(clear).toHaveBeenCalled();
    expect(remove).toHaveBeenCalledWith('visibilitychange', expect.any(Function));
  });
  it('timeline lists CREATED and a status change, never VIEWED, and is empty only without events', async () => {
    const d = sampleDetail({ status: 'IN_PROGRESS' });
    d.events.push(
      { eventId: 2, eventType: 'VIEWED', fromStatus: null, toStatus: null, fromPriority: null, toPriority: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ben', traceId: null, occurredAt: '2026-11-20T11:00:00Z' },
      { eventId: 3, eventType: 'STATUS_CHANGED', fromStatus: 'OPEN', toStatus: 'IN_PROGRESS', fromPriority: null, toPriority: null, actorRealm: 'PLATFORM', actorDisplayName: 'Ben', traceId: null, occurredAt: '2026-11-20T12:00:00Z' },
    );
    const { fixture, el } = setup(d);
    await flush(fixture);
    const items = [...el.querySelectorAll('.timeline li')].map((li) => li.textContent);
    expect(items).toHaveLength(2);
    expect(items[0]).toContain('Talep oluşturuldu');
    expect(items[1]).toContain('Durum: Açık → İşlemde');
    expect(el.querySelector('.timeline')!.textContent).not.toContain('Henüz hareket yok');
  });
});
