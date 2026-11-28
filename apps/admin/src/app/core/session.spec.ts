import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { PlatformApi } from './api';
import { fakeFetch, json, problem, testProviders } from './helpers';
import { Session } from './session';

describe('Session MFA', () => {
  it('redirects to /mfa-kurulum on 403 MFA_ENROLLMENT_REQUIRED from any call', async () => {
    const f = fakeFetch(() => problem(403, 'MFA_ENROLLMENT_REQUIRED'));
    TestBed.configureTestingModule({ providers: [provideRouter([]), ...testProviders(f.fetch)] });
    const nav = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    TestBed.inject(Session);
    await TestBed.inject(PlatformApi).list(null, null).catch(() => null);
    expect(nav).toHaveBeenCalledWith('/mfa-kurulum');
  });

  it('login 202 leaves the user signed out; verifyMfa signs in', async () => {
    const u = { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: true };
    const f = fakeFetch((c) => (c.url.endsWith('/login') ? json(202, { mfaRequired: true, expiresInSeconds: 300 }) : json(200, u)));
    TestBed.configureTestingModule({ providers: [provideRouter([]), ...testProviders(f.fetch)] });
    const s = TestBed.inject(Session);
    await s.login('a', 'b');
    expect(s.user()).toBeNull();
    await s.verifyMfa({ code: '123456' });
    expect(s.user()).toEqual(u);
  });
});
