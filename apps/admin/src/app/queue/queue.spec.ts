import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { fakeFetch, flush, json, problem, sampleDetail, testProviders } from '../core/helpers';
import type { SupportRequestSummary } from '../core/types';
import { QueueComponent } from './queue';

const item = (n: number, over: Partial<SupportRequestSummary> = {}): SupportRequestSummary => {
  const { messages: _m, events: _e, clientChannel: _c, appVersion: _a, route: _r, lastTraceId: _l, ...s } = sampleDetail();
  return { ...s, supportRequestId: `id-${n}`, number: n, title: `Konu ${n}`, ...over };
};

function setup(handler: Parameters<typeof fakeFetch>[0], durum: string | null = null) {
  const f = fakeFetch(handler);
  TestBed.configureTestingModule({
    imports: [QueueComponent],
    providers: [
      provideRouter([]),
      ...testProviders(f.fetch),
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(durum ? { durum } : {}) } } },
    ],
  });
  const fixture = TestBed.createComponent(QueueComponent);
  fixture.detectChanges();
  return { fixture, el: fixture.nativeElement as HTMLElement, calls: f.calls };
}
const btn = (el: HTMLElement, text: string) => [...el.querySelectorAll('button')].find((b) => b.textContent?.includes(text)) as HTMLButtonElement;

describe('QueueComponent', () => {
  it('shows skeletons first, then rows with status text, ball and priority text', async () => {
    const { fixture, el } = setup(() => json(200, { items: [item(1), item(2, { status: 'WAITING_ON_CUSTOMER', priority: 'HIGH' })], nextCursor: null }));
    expect(el.querySelector('.skeleton')).not.toBeNull();
    await flush(fixture);
    const rows = el.querySelectorAll('tbody tr');
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('Destek');
    expect(rows[1].textContent).toContain('Müşteriden yanıt bekleniyor');
    expect(rows[1].textContent).toContain('Yüksek');
    expect(rows[1].textContent).toContain('Müşteri');
  });

  it('shows no user name, e-mail or ids beyond the link', async () => {
    const { fixture, el } = setup(() => json(200, { items: [item(1)], nextCursor: null }));
    await flush(fixture);
    expect(el.textContent).toContain('Ayşe Demir');
    expect(el.textContent).not.toMatch(/@|id-1/);
  });

  it('appends the next keyset page and shows "Listenin sonu." when the cursor ends', async () => {
    const { fixture, el, calls } = setup((c) =>
      c.url.includes('cursor=c1') ? json(200, { items: [item(3)], nextCursor: null }) : json(200, { items: [item(1), item(2)], nextCursor: 'c1' }));
    await flush(fixture);
    expect(el.textContent).not.toContain('Listenin sonu.');
    btn(el, 'Daha eski talepler').click();
    await flush(fixture);
    expect(el.querySelectorAll('tbody tr')).toHaveLength(3);
    expect(el.textContent).toContain('Listenin sonu.');
    expect(el.textContent).toContain('Yüklenen: 3');
    expect(calls[1].url).toContain('cursor=c1');
  });

  it('filters by exact status and resets the list', async () => {
    const { fixture, el, calls } = setup(() => json(200, { items: [], nextCursor: null }));
    await flush(fixture);
    expect(el.textContent).toContain('Henüz destek talebi yok.');
    btn(el, 'İşlemde').click();
    await flush(fixture);
    expect(calls.at(-1)!.url).toContain('status=IN_PROGRESS');
    expect(el.textContent).toContain('Bu durumda talep yok.');
    expect(btn(el, 'İşlemde').getAttribute('aria-pressed')).toBe('true');
  });

  it('shows an error with the trace id and keeps already loaded rows on a failed load-more', async () => {
    const { fixture, el } = setup((c) => (c.url.includes('cursor=') ? problem(500, 'INTERNAL_ERROR') : json(200, { items: [item(1)], nextCursor: 'c1' })));
    await flush(fixture);
    btn(el, 'Daha eski talepler').click();
    await flush(fixture);
    expect(el.querySelector('[role="alert"]')!.textContent).toContain('Talepler yüklenemedi.');
    expect(el.querySelector('[role="alert"]')!.textContent).toContain('trace-1');
    expect(el.querySelectorAll('tbody tr')).toHaveLength(1);
  });

  it('reloads page 1 with a quiet note on a 400 for a bad cursor', async () => {
    const { fixture, el } = setup((c) => (c.url.includes('cursor=') ? problem(400, 'VALIDATION_FAILED') : json(200, { items: [item(1)], nextCursor: 'bad' })));
    await flush(fixture);
    btn(el, 'Daha eski talepler').click();
    await flush(fixture);
    expect(el.textContent).toContain('Liste yenilendi.');
    expect(el.querySelectorAll('tbody tr')).toHaveLength(1);
  });
});
