// Test helpers (no vitest globals so tsconfig.app.json still type-checks this file).
import type { Provider } from '@angular/core';
import { COOKIE_READER, PLATFORM_FETCH } from './api';
import type { SupportRequestDetail } from './types';

export interface Call {
  url: string;
  method: string;
  headers: Record<string, string>;
  body: unknown;
}

export const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
export const empty = (status = 204, headers: Record<string, string> = {}) => new Response(null, { status, headers });
export const problem = (status: number, code: string, extra: Record<string, unknown> = {}, headers: Record<string, string> = {}) =>
  json(status, { type: 'x', title: code, status, detail: 'SECRET server detail', traceId: 'trace-1', code, ...extra }, headers);

export function fakeFetch(handler: (c: Call) => Response | Promise<Response>) {
  const calls: Call[] = [];
  const fetchFn = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const call: Call = {
      url: String(input),
      method: init?.method ?? 'GET',
      headers: { ...(init?.headers as Record<string, string> | undefined) },
      body: typeof init?.body === 'string' ? JSON.parse(init.body) : undefined,
    };
    calls.push(call);
    return handler(call);
  }) as typeof fetch;
  return { calls, fetch: fetchFn };
}

export const testProviders = (fetchFn: typeof fetch, cookie: string | null = 'tok'): Provider[] => [
  { provide: PLATFORM_FETCH, useValue: fetchFn },
  { provide: COOKIE_READER, useValue: () => cookie },
];

export const ID = '11111111-2222-3333-4444-555555555555';

export function sampleDetail(over: Partial<SupportRequestDetail> = {}): SupportRequestDetail {
  return {
    supportRequestId: ID, number: 12, category: 'ERROR', priority: 'NORMAL', title: 'Rapor açılmıyor', status: 'OPEN',
    requesterDisplayName: 'Ayşe Demir', requesterRoles: ['Manager'], createdAt: '2026-11-20T10:00:00Z', updatedAt: '2026-11-20T10:05:00Z',
    etag: '"v1"', clientChannel: 'web', appVersion: '1.0', route: '/reports', lastTraceId: null,
    messages: [{ messageId: 1, authorRealm: 'COMPANY', authorDisplayName: 'Ayşe Demir', isOwn: false, body: 'Merhaba https://evil.example/x', createdAt: '2026-11-20T10:00:00Z' }],
    events: [
      { eventId: 1, eventType: 'CREATED', fromStatus: null, toStatus: 'OPEN', fromPriority: null, toPriority: null, actorRealm: 'COMPANY', actorDisplayName: 'Ayşe Demir', traceId: null, occurredAt: '2026-11-20T10:00:00Z' },
    ],
    ...over,
  };
}

export async function flush(fixture: { detectChanges(): void }): Promise<void> {
  for (let i = 0; i < 6; i++) {
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  }
}
