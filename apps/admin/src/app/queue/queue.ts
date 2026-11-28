import { Component, DestroyRef, OnInit, inject, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiError, PlatformApi } from '../core/api';
import {
  PRIORITY_GLYPH, STATUS_ICON, STATUS_LABEL, STATUS_TONE, ball, categoryLabel, fmtDateTime, priorityLabel, relative, statusLabel,
} from '../core/format';
import type { SupportRequestSummary, SupportStatus } from '../core/types';

export const FILTERS: ReadonlyArray<{ value: SupportStatus | null; label: string }> = [
  { value: null, label: 'Tümü' },
  { value: 'OPEN', label: STATUS_LABEL['OPEN'] },
  { value: 'IN_PROGRESS', label: STATUS_LABEL['IN_PROGRESS'] },
  { value: 'WAITING_ON_CUSTOMER', label: STATUS_LABEL['WAITING_ON_CUSTOMER'] },
  { value: 'RESOLVED', label: STATUS_LABEL['RESOLVED'] },
  { value: 'CLOSED', label: STATUS_LABEL['CLOSED'] },
];
const POLL_MS = 60_000;

@Component({
  selector: 'app-queue',
  imports: [RouterLink],
  templateUrl: './queue.html',
})
export class QueueComponent implements OnInit {
  private readonly api = inject(PlatformApi);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly filters = FILTERS;
  protected readonly status = signal<SupportStatus | null>(null);
  protected readonly items = signal<SupportRequestSummary[]>([]);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly loadingMore = signal(false);
  protected readonly error = signal<{ trace: string | null } | null>(null);
  protected readonly note = signal('');
  protected readonly announce = signal('');
  protected readonly pollFailures = signal(0);
  private pages = 0;
  private seq = 0; // drops results of a superseded load

  protected readonly c = { statusLabel, priorityLabel, categoryLabel, fmtDateTime, relative, ball, PRIORITY_GLYPH, STATUS_ICON, STATUS_TONE };

  ngOnInit(): void {
    const d = this.route.snapshot.queryParamMap.get('durum');
    this.status.set(FILTERS.some((f) => f.value === d) ? (d as SupportStatus) : null);
    void this.loadFirst();
    const timer = setInterval(() => document.visibilityState === 'visible' && void this.poll(), POLL_MS);
    const onVisible = () => document.visibilityState === 'visible' && void this.poll();
    document.addEventListener('visibilitychange', onVisible);
    this.destroyRef.onDestroy(() => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', onVisible);
    });
  }

  protected setFilter(v: SupportStatus | null): void {
    if (v === this.status()) return;
    this.status.set(v);
    void this.router.navigate([], { queryParams: { durum: v }, queryParamsHandling: 'merge', replaceUrl: true });
    void this.loadFirst();
  }

  protected async loadFirst(note = ''): Promise<void> {
    const my = ++this.seq;
    this.loading.set(true);
    this.error.set(null);
    this.note.set('');
    try {
      const page = await this.api.list(this.status(), null);
      if (my !== this.seq) return;
      this.items.set(page.items);
      this.nextCursor.set(page.nextCursor);
      this.pages = 1;
      this.note.set(note);
    } catch (e) {
      if (my === this.seq) this.error.set({ trace: e instanceof ApiError ? e.traceId : null });
    } finally {
      if (my === this.seq) this.loading.set(false);
    }
  }

  protected async loadMore(): Promise<void> {
    const cursor = this.nextCursor();
    if (!cursor || this.loadingMore()) return;
    this.loadingMore.set(true);
    this.error.set(null);
    try {
      const page = await this.api.list(this.status(), cursor);
      this.items.update((cur) => [...cur, ...page.items]);
      this.nextCursor.set(page.nextCursor);
      this.pages++;
      this.announce.set(`${page.items.length} talep daha yüklendi.`);
    } catch (e) {
      if (e instanceof ApiError && e.status === 400) {
        // Bad or tampered cursor: drop it and start over.
        await this.loadFirst('Liste yenilendi.');
      } else {
        this.error.set({ trace: e instanceof ApiError ? e.traceId : null });
      }
    } finally {
      this.loadingMore.set(false);
    }
  }

  /** Refresh page 1 and merge by id, keeping rows loaded below. Listing writes no VIEWED event. */
  protected async poll(): Promise<void> {
    if (this.loading() || this.loadingMore()) return;
    const my = this.seq;
    try {
      const page = await this.api.list(this.status(), null);
      if (my !== this.seq) return;
      const old = this.items();
      const changed = page.items.filter((n) => {
        const o = old.find((x) => x.supportRequestId === n.supportRequestId);
        return !o || o.updatedAt !== n.updatedAt;
      }).length;
      const ids = new Set(page.items.map((i) => i.supportRequestId));
      this.items.set([...page.items, ...old.filter((o) => !ids.has(o.supportRequestId))]);
      if (this.pages <= 1) this.nextCursor.set(page.nextCursor);
      if (changed) this.announce.set(`Listede ${changed} yeni hareket.`);
      this.pollFailures.set(0);
    } catch {
      this.pollFailures.update((n) => n + 1);
    }
  }
}
