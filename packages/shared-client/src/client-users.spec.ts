import { describe, expect, it, vi } from 'vitest';
import { ApiClient } from './client';
import { ApiError } from './errors';

const id = '5a1c9e20-84d7-4f0b-b2a3-6c0f1d7e3b42';
const user = {
  userId: id, userName: 'ayse', displayName: 'Ayşe', roles: ['Shelf'], isActive: true, mustChangePassword: true,
  createdAt: '2026-11-26T10:00:00Z', deactivatedAt: null, etag: '"u1"',
};

function json(status: number, body: unknown, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function recorder(respond: () => Response) {
  const calls: { url: string; init: RequestInit; headers: Record<string, string> }[] = [];
  const fetchFn = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init, headers: init.headers as Record<string, string> });
    return respond();
  });
  return { calls, fetchFn };
}

const client = (fetchFn: unknown) => new ApiClient({ baseUrl: '', fetch: fetchFn as never, readCsrfToken: () => 'csrf-tok' });

describe('user management client (contract 0.5.21)', () => {
  it('lists users with filters and reads one with its ETag', async () => {
    const list = recorder(() => json(200, { items: [user], totalCount: 1, page: 1, pageSize: 20 }));
    await client(list.fetchFn).listUsers({ isActive: true, role: 'Shelf', q: 'ay', sort: '-createdAt' });
    expect(list.calls[0]!.url).toBe('/api/v1/users?isActive=true&role=Shelf&q=ay&sort=-createdAt');
    const one = recorder(() => json(200, user, { ETag: '"u1"' }));
    expect((await client(one.fetchFn).getUser(id)).etag).toBe('"u1"');
    expect(() => client(one.fetchFn).getUser('x')).toThrow(RangeError);
  });

  it('sends If-Match and csrf on edits, none on reset', async () => {
    const edit = recorder(() => json(200, user, { ETag: '"u2"' }));
    await client(edit.fetchFn).replaceUserRoles(id, { roles: ['Shelf', 'Sales'] }, '"u1"');
    expect(edit.calls[0]!.url).toBe(`/api/v1/users/${id}/roles`);
    expect(edit.calls[0]!.init.method).toBe('PUT');
    expect(edit.calls[0]!.headers).toMatchObject({ 'If-Match': '"u1"', 'X-XSRF-TOKEN': 'csrf-tok' });
    const reset = recorder(() => json(200, user, { ETag: '"u3"' }));
    await client(reset.fetchFn).resetUserPassword(id, 'a-long-new-password');
    expect(reset.calls[0]!.url).toBe(`/api/v1/users/${id}/reset-password`);
    expect(reset.calls[0]!.headers['If-Match']).toBeUndefined();
  });

  it('exposes password rejection reasons only for PASSWORD_REJECTED', async () => {
    const rejected = recorder(() => new Response(JSON.stringify({ type: 't', title: 'x', status: 400, detail: 'd', traceId: 't', code: 'PASSWORD_REJECTED', reasons: ['TooShort', 'SameAsCurrent'] }), { status: 400, headers: { 'Content-Type': 'application/problem+json' } }));
    const error = await client(rejected.fetchFn).changeOwnPassword({ currentPassword: 'a', newPassword: 'b' }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).passwordRejectionReasons).toEqual(['TooShort', 'SameAsCurrent']);
    expect(rejected.calls[0]!.url).toBe('/api/v1/auth/password');
  });
});
