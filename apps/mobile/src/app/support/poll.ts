import { DestroyRef, effect, inject, untracked } from '@angular/core';
import { ConnectivityService } from '../core/connectivity';

/**
 * Polls only while the Ionic page is active (call enter()/leave() from ionViewDidEnter/ionViewWillLeave) and the document is
 * visible. Offline: ticks are skipped and one refetch runs when the connection returns. `delay()` may return null to stop.
 */
export class PagePoller {
  private timer: ReturnType<typeof setTimeout> | null = null;
  private active = false;
  private wasOffline = false;
  private entered = false;
  private readonly offline = inject(ConnectivityService).offline;
  private readonly onVisibility = () => {
    if (document.hidden) this.clear();
    else if (this.active) this.enter();
  };

  constructor(private readonly run: () => Promise<unknown> | void, private readonly delay: () => number | null) {
    effect(() => {
      const off = this.offline();
      if (this.wasOffline && !off && this.active) untracked(() => void this.run());
      this.wasOffline = off;
    });
    document.addEventListener('visibilitychange', this.onVisibility);
    inject(DestroyRef).onDestroy(() => {
      this.leave();
      document.removeEventListener('visibilitychange', this.onVisibility);
    });
  }

  /** Keeps polling; the first entry skips the immediate fetch (the component loads in its constructor), later entries and resume refetch. */
  enter(): void {
    this.active = true;
    if (this.entered) void this.run();
    this.entered = true;
    this.schedule();
  }

  leave(): void {
    this.active = false;
    this.clear();
  }

  /** Re-arm after a run changed the interval (for example status became CLOSED). */
  schedule(): void {
    this.clear();
    const ms = this.delay();
    if (!this.active || document.hidden || ms === null) return;
    this.timer = setTimeout(async () => {
      this.timer = null;
      if (!this.offline()) await this.run();
      this.schedule();
    }, ms);
  }

  private clear(): void {
    if (this.timer !== null) clearTimeout(this.timer);
    this.timer = null;
  }
}
