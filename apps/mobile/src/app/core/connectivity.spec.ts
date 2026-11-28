import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ApiClient } from '@yapi/shared-client';
import { ConnectivityService, PROBE_MS } from './connectivity';
import { SessionService } from './session.service';
import { ShellComponent } from '../shell/shell';

describe('ConnectivityService', () => {
  afterEach(() => vi.useRealTimers());

  it('a failed request marks offline, any HTTP response (even 500) marks online', async () => {
    const svc = new ConnectivityService();
    const inner = vi.fn().mockRejectedValueOnce(new TypeError('Load failed')).mockResolvedValueOnce(new Response(null, { status: 500 }));
    const f = svc.wrapFetch('https://api.test', inner);
    await expect(f('https://api.test/x')).rejects.toThrow('Load failed');
    expect(svc.offline()).toBe(true);
    await f('https://api.test/x');
    expect(svc.offline()).toBe(false);
  });

  it('while offline it probes every 5 s without auth and recovers on a 401', async () => {
    vi.useFakeTimers();
    const svc = new ConnectivityService();
    const inner = vi.fn().mockRejectedValueOnce(new DOMException('aborted', 'AbortError')).mockResolvedValue(new Response(null, { status: 401 }));
    const f = svc.wrapFetch('https://api.test', inner);
    await expect(f('https://api.test/x')).rejects.toBeTruthy();
    expect(svc.offline()).toBe(true);
    await vi.advanceTimersByTimeAsync(PROBE_MS);
    expect(inner).toHaveBeenLastCalledWith('https://api.test/api/v1/auth/me', expect.objectContaining({ method: 'GET', credentials: 'omit' }));
    expect(svc.offline()).toBe(false);
    inner.mockClear();
    await vi.advanceTimersByTimeAsync(PROBE_MS * 2);
    expect(inner).not.toHaveBeenCalled(); // probing stops once online
  });

  it('the shell shows the band only while offline', async () => {
    TestBed.configureTestingModule({ imports: [ShellComponent], providers: [provideRouter([]), { provide: ApiClient, useValue: {} }] });
    (TestBed.inject(SessionService) as unknown as { userSignal: { set(v: unknown): void } }).userSignal.set({
      userId: '1', userName: 'a', displayName: 'A', roles: [], permissions: ['Stock.Read'], mustChangePassword: false,
    });
    const svc = TestBed.inject(ConnectivityService);
    const fixture = TestBed.createComponent(ShellComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('.offline-band')).toBeNull();
    const f = svc.wrapFetch('', vi.fn().mockRejectedValue(new TypeError('x')));
    await f('x').catch(() => undefined);
    fixture.detectChanges();
    expect(el.querySelector('.offline-band')?.textContent).toContain('Sunucuya ulaşılamıyor');
    expect(el.classList.contains('is-offline')).toBe(true);
    expect(el.querySelector('.offline-band')?.getAttribute('role')).toBe('status');
  });
});
