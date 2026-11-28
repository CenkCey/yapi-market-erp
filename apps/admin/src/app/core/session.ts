import { Injectable, inject, signal } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { ApiError, PlatformApi } from './api';
import { safeReturn } from './format';
import type { MfaChallenge, PlatformUser } from './types';

@Injectable({ providedIn: 'root' })
export class Session {
  private readonly api = inject(PlatformApi);
  private readonly router = inject(Router);
  readonly user = signal<PlatformUser | null>(null);
  /** True after a 401 while signed in; the login page shows the "session ended" notice. */
  readonly expired = signal(false);
  /** One-shot notice for the login page after a deliberate sign-out. */
  readonly signedOut = signal(false);
  private booting: Promise<void> | null = null;

  constructor() {
    this.api.hooks = {
      onUnauthorized: () => this.expire(),
      onPasswordChangeRequired: () => {
        const u = this.user();
        if (u && !u.mustChangePassword) this.user.set({ ...u, mustChangePassword: true });
        void this.router.navigateByUrl('/sifre');
      },
      onMfaEnrollmentRequired: () => void this.router.navigateByUrl('/mfa-kurulum'),
    };
  }

  /** getCsrfToken then getCurrentPlatformUser, once. A 401 or any failure leaves the user signed out. */
  boot(): Promise<void> {
    this.booting ??= (async () => {
      try {
        await this.api.getCsrfToken();
        this.user.set(await this.api.me());
      } catch (e) {
        if (!(e instanceof ApiError)) throw e;
        this.user.set(null);
      }
    })();
    return this.booting;
  }

  /** Returns the challenge (step 2 needed, no session) or the signed-in user. */
  async login(userName: string, password: string): Promise<PlatformUser | MfaChallenge> {
    const r = await this.api.login(userName, password);
    if ('mfaRequired' in r) return r;
    this.signIn(r);
    return r;
  }

  async verifyMfa(input: { code: string } | { recoveryCode: string }): Promise<PlatformUser> {
    const u = await this.api.verifyMfa(input);
    this.signIn(u);
    return u;
  }

  private signIn(u: PlatformUser): void {
    this.user.set(u);
    this.expired.set(false);
    this.signedOut.set(false);
  }

  async logout(): Promise<void> {
    try {
      await this.api.logout();
    } catch {
      // The session may already be gone; the local state is cleared either way.
    }
    this.user.set(null);
    this.signedOut.set(true);
    await this.router.navigateByUrl('/giris');
  }

  async refreshUser(): Promise<void> {
    this.user.set(await this.api.me());
  }

  private expire(): void {
    if (!this.user()) return;
    this.user.set(null);
    this.expired.set(true);
    const donus = safeReturn(this.router.url.split('?')[0]);
    void this.router.navigate(['/giris'], { queryParams: donus ? { donus } : {} });
  }
}

/** Signed in and password already changed. */
export const authGuard: CanActivateFn = async (_r, state) => {
  const s = inject(Session);
  const router = inject(Router);
  await s.boot();
  const u = s.user();
  if (!u) {
    const donus = safeReturn(state.url.split('?')[0]);
    return router.createUrlTree(['/giris'], { queryParams: donus ? { donus } : {} });
  }
  return u.mustChangePassword ? router.createUrlTree(['/sifre']) : true;
};

/** Signed in (even with mustChangePassword). */
export const signedInGuard: CanActivateFn = async () => {
  const s = inject(Session);
  const router = inject(Router); // inject() only works before the first await
  await s.boot();
  return s.user() ? true : router.createUrlTree(['/giris']);
};

export const anonymousGuard: CanActivateFn = async () => {
  const s = inject(Session);
  const router = inject(Router);
  await s.boot();
  const u = s.user();
  if (!u) return true;
  return router.createUrlTree([u.mustChangePassword ? '/sifre' : '/talepler']);
};
