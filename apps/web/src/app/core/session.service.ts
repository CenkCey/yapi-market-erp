import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ApiClient, CurrentUser } from '@yapi/shared-client';
import { clearTrace } from '../support/support-context';

export type SessionStatus = 'unknown' | 'authenticated' | 'anonymous';

@Injectable({ providedIn: 'root' })
export class SessionService {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private restoring: Promise<void> | null = null;
  private pendingCorridor: Promise<void> | null = null;

  private readonly userSignal = signal<CurrentUser | null>(null);
  private readonly statusSignal = signal<SessionStatus>('unknown');

  readonly currentUser = this.userSignal.asReadonly();
  readonly status = this.statusSignal.asReadonly();
  readonly isAuthenticated = computed(() => this.statusSignal() === 'authenticated');

  /** Restores the cookie session once via /auth/me. 401 (or any failure) means anonymous. */
  restore(): Promise<void> {
    this.restoring ??= this.api.getCurrentUser().then(
      (user) => this.setUser(user),
      () => this.clear(),
    );
    return this.restoring;
  }

  /** Throws ApiError / NetworkError on failure. The password is never kept. */
  async login(userName: string, password: string): Promise<void> {
    const user = await this.api.login({ userName, password });
    this.restoring = Promise.resolve();
    this.setUser(user);
  }

  async logout(): Promise<void> {
    try {
      await this.api.logout();
    } catch {
      // Local sign-out proceeds regardless; the server session expires on its own.
    }
    this.clear();
    await this.router.navigate(['/giris']);
  }

  /** Re-reads /auth/me (e.g. after a password change). Failure keeps the current state; a 401 is handled by the fetch wrapper. */
  async refresh(): Promise<boolean> {
    try {
      this.setUser(await this.api.getCurrentUser());
      return true;
    } catch {
      return false; // keep the previous state
    }
  }

  /** After a confirmed password change when me could not be re-read: drop the flag locally so the guard does not bounce the user. */
  clearMustChangePassword(): void {
    const user = this.userSignal();
    if (user) this.userSignal.set({ ...user, mustChangePassword: false });
  }

  /** A 403 PASSWORD_CHANGE_REQUIRED from any call (stale flag): reload me, then the guard corridor takes over. */
  passwordChangeRequired(): Promise<void> {
    // Concurrent 403s share one reload and one navigation.
    this.pendingCorridor ??= this.runCorridor().finally(() => (this.pendingCorridor = null));
    return this.pendingCorridor;
  }

  private async runCorridor(): Promise<void> {
    await this.refresh();
    const url = this.router.url;
    if (this.currentUser()?.mustChangePassword && !url.startsWith('/hesabim/sifre')) {
      await this.router.navigate(['/hesabim/sifre'], { queryParams: url && !url.startsWith('/giris') ? { returnUrl: url } : {} });
    }
  }

  /** Called when any non-/auth/me request returned 401: drop the session and go to login. */
  expire(): void {
    const wasAuthenticated = this.isAuthenticated();
    this.clear();
    if (wasAuthenticated) {
      const returnUrl = this.router.url;
      void this.router.navigate(['/giris'], { queryParams: returnUrl && !returnUrl.startsWith('/giris') ? { returnUrl } : {} });
    }
  }

  private setUser(user: CurrentUser): void {
    this.userSignal.set(user);
    this.statusSignal.set('authenticated');
  }

  private clear(): void {
    clearTrace();
    this.userSignal.set(null);
    this.statusSignal.set('anonymous');
    this.restoring = Promise.resolve();
  }
}
