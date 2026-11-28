import { Injectable, signal } from '@angular/core';

export const MAX_RECENT = 8;

/** Session-only recent VariantIds (ADR-043): memory only, never written to storage, cleared on logout. */
@Injectable({ providedIn: 'root' })
export class RecentVariantsService {
  private readonly ids = signal<number[]>([]);
  readonly recent = this.ids.asReadonly();

  add(id: number): void {
    this.ids.update((list) => [id, ...list.filter((x) => x !== id)].slice(0, MAX_RECENT));
  }

  clear(): void {
    this.ids.set([]);
  }
}
