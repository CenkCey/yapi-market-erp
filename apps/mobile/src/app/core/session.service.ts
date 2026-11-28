import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { NavController } from '@ionic/angular';
import { ApiClient, CurrentUser } from '@yapi/shared-client';
import { NavBadgesService } from '../shell/nav-badges';
import { RecentVariantsService } from './recent-variants';

export type SessionStatus = 'unknown' | 'authenticated' | 'anonymous';

/** Fixed, non-personal label sent with the token request. */
export const DEVICE_LABEL = 'Yapı Market mobil';

@Injectable({ providedIn: 'root' })
export class SessionService {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly nav = inject(NavController);
  private readonly recent = inject(RecentVariantsService);
  private readonly badges = inject(NavBadgesService);
  private restoring: Promise<void> | null = null;

  private readonly userSignal = signal<CurrentUser | null>(null);
  private readonly statusSignal = signal<SessionStatus>('unknown');

  readonly currentUser = this.userSignal.asReadonly();
  readonly status = this.statusSignal.asReadonly();
  readonly isAuthenticated = computed(() => this.statusSignal() === 'authenticated');

  /** At app start: if the token store holds a session, validate it via /auth/me; any failure means anonymous. */
  restore(): Promise<void> {
    this.restoring ??= this.doRestore();
    return this.restoring;
  }

  private async doRestore(): Promise<void> {
    try {
      if (!(await this.api.hasStoredSession())) {
        this.clear();
        return;
      }
      this.setUser(await this.api.getCurrentUser());
    } catch {
      this.clear();
    }
  }

  /** Reloads /auth/me (after a password change clears mustChangePassword). A failure keeps the current user. */
  async refresh(): Promise<void> {
    this.setUser(await this.api.getCurrentUser());
  }

  /** Throws ApiError / NetworkError on failure. The password is never kept or logged. */
  async login(userName: string, password: string): Promise<void> {
    const user = await this.api.signIn({ userName, password, deviceLabel: DEVICE_LABEL });
    this.restoring = Promise.resolve();
    this.setUser(user);
  }

  async logout(): Promise<void> {
    try {
      await this.api.signOut();
    } catch {
      // signOut clears the local tokens even when the network call fails.
    }
    this.clear();
    this.toLoginRoot();
    await this.router.navigate(['/giris']);
  }

  /** Session is definitely gone (refresh rejected / 401): drop it and return to login. */
  expire(): void {
    const wasAuthenticated = this.isAuthenticated();
    this.clear();
    if (wasAuthenticated) {
      this.toLoginRoot();
      void this.router.navigate(['/giris']);
    }
  }

  /** Root navigation drops Ionic's cached pages, so the next user never sees the previous user's screens (or an open menu). */
  private toLoginRoot(): void {
    this.nav.setDirection('root', false);
  }

  private setUser(user: CurrentUser): void {
    this.userSignal.set(user);
    this.statusSignal.set('authenticated');
  }

  private clear(): void {
    this.recent.clear();
    this.badges.clear();
    this.userSignal.set(null);
    this.statusSignal.set('anonymous');
    this.restoring = Promise.resolve();
  }
}
