import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { routes } from './app.routes';
import { flush } from './core/helpers';
import { fakeFetch, json, problem, testProviders } from './core/helpers';
import { App } from './app';

describe('root route with a signed-in, not enrolled session', () => {
  it('/ lands on /mfa-kurulum via /talepler and the 403 hook', async () => {
    const me = { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: false };
    const f = fakeFetch((c) => (c.url.includes('/support-requests') ? problem(403, 'MFA_ENROLLMENT_REQUIRED') : c.url.endsWith('/auth/me') ? json(200, me) : new Response(null, { status: 204 })));
    TestBed.configureTestingModule({ imports: [App], providers: [provideRouter(routes), ...testProviders(f.fetch)] });
    const fixture = TestBed.createComponent(App);
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/');
    await flush(fixture);
    expect(router.url).toBe('/mfa-kurulum');
    expect((fixture.nativeElement as HTMLElement).querySelector('main h1')!.textContent).toContain('İki adımlı');
  });

  it('/giris with a signed-in session redirects to /talepler', async () => {
    const me = { userName: 'a', displayName: 'A', role: 'SupportAgent', mustChangePassword: false, mfaEnabled: false };
    const f = fakeFetch((c) => (c.url.includes('/support-requests') ? json(200, { items: [], nextCursor: null }) : c.url.endsWith('/auth/me') ? json(200, me) : new Response(null, { status: 204 })));
    TestBed.configureTestingModule({ imports: [App], providers: [provideRouter(routes), ...testProviders(f.fetch)] });
    const fixture = TestBed.createComponent(App);
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/giris');
    await flush(fixture);
    expect(router.url).toBe('/talepler');
  });
});
