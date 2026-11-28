import { Injectable, signal } from '@angular/core';

/**
 * Dock badge counts fed only by data screens already load (home dashboard, request and shipment lists); never fetched
 * for the badge. null = unknown (hidden). Cleared on logout.
 */
@Injectable({ providedIn: 'root' })
export class NavBadgesService {
  readonly openRequests = signal<number | null>(null);
  readonly inTransit = signal<number | null>(null);

  /** Badge value for a dock route; undefined for routes without a badge. */
  forRoute(route: string): number | null | undefined {
    return route === '/talepler' ? this.openRequests() : route === '/teslim-al' ? this.inTransit() : undefined;
  }

  clear(): void {
    this.openRequests.set(null);
    this.inTransit.set(null);
  }
}
