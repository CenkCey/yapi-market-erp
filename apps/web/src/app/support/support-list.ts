import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink, ParamMap } from '@angular/router';
import { ApiClient, SupportRequestSummary, SupportStatus } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { CATEGORY_LABELS, STATUS_INFO, STATUS_ORDER, ago, statusBadge, statusLabel, supportFailure, when } from './support-format';

export const SUPPORT_PAGE_SIZE = 20;
export const LIST_POLL_MS = 60_000;
const SEEN_KEY = 'support.seen';

export interface ListState { status: SupportStatus | undefined; scope: 'own' | 'all'; page: number }
/** Untrusted URL to state: junk falls back to defaults; scope=all only with ViewAll. */
export function parseListQuery(map: ParamMap, canViewAll: boolean): ListState {
  const s = map.get('durum') as SupportStatus | null;
  const p = Number(map.get('sayfa'));
  return {
    status: s && STATUS_ORDER.includes(s) ? s : undefined,
    scope: canViewAll && map.get('kapsam') === 'tumu' ? 'all' : 'own',
    page: Number.isInteger(p) && p > 0 ? p : 1,
  };
}

/** Remembered by the detail page when a request is opened (client-only unseen dot). */
export function markSeen(id: string, updatedAt: string): void {
  try {
    const all = JSON.parse(sessionStorage.getItem(SEEN_KEY) ?? '{}') as Record<string, string>;
    all[id] = updatedAt;
    sessionStorage.setItem(SEEN_KEY, JSON.stringify(all));
  } catch { /* storage unavailable: no dot */ }
}

/** `/destek`: own requests (Manager: toggle to all). Permissions are UI hints; the API is authoritative. */
@Component({ selector: 'app-support-list', imports: [RouterLink], templateUrl: './support-list.html' })
export class SupportListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly statuses = STATUS_ORDER;
  protected readonly info = STATUS_INFO;
  protected readonly categoryLabels = CATEGORY_LABELS;
  protected readonly badge = statusBadge;
  protected readonly label = statusLabel;
  protected readonly ago = ago;
  protected readonly when = when;
  protected readonly skeleton = [1, 2, 3, 4, 5];

  protected readonly canViewAll = computed(() => !!this.session.currentUser()?.permissions.includes('Support.ViewAll'));
  protected readonly state = signal<ListState>({ status: undefined, scope: 'own', page: 1 });
  protected readonly items = signal<SupportRequestSummary[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly loaded = signal(false);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / SUPPORT_PAGE_SIZE)));
  private readonly seen = this.readSeen();

  private seq = 0;
  private key: string | null = null;
  private timer: ReturnType<typeof setInterval> | undefined;
  private readonly onVisible = () => { if (document.visibilityState === 'visible') void this.load(true); };

  ngOnInit(): void {
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const s = parseListQuery(map, this.canViewAll());
      const key = JSON.stringify(s);
      if (key === this.key) return;
      this.key = key;
      this.state.set(s);
      void this.load();
    });
    // Poll only while the tab is visible; refetch when it becomes visible again.
    this.timer = setInterval(() => { if (document.visibilityState === 'visible') void this.load(true); }, LIST_POLL_MS);
    document.addEventListener('visibilitychange', this.onVisible);
    this.destroyRef.onDestroy(() => { clearInterval(this.timer); document.removeEventListener('visibilitychange', this.onVisible); this.seq++; });
  }

  protected async load(quiet = false): Promise<void> {
    const seq = ++this.seq;
    const s = this.state();
    if (!quiet) { this.loading.set(true); this.error.set(null); }
    try {
      const r = await this.api.listSupportRequests({ page: s.page, pageSize: SUPPORT_PAGE_SIZE, scope: s.scope, ...(s.status ? { status: s.status } : {}) });
      if (seq !== this.seq) return;
      this.items.set(r.items);
      this.totalCount.set(r.totalCount);
      this.error.set(null);
      this.loaded.set(true);
    } catch (e) {
      if (seq !== this.seq) return;
      const f = supportFailure(e);
      if (f.kind === 'forbidden' && s.scope === 'all') { this.go({ scope: 'own' }); return; }
      if (!quiet) this.error.set(f.kind === 'network' ? 'Bağlantı kurulamadı. Biraz sonra tekrar deneyin.' : 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.');
    } finally {
      if (seq === this.seq) this.loading.set(false);
    }
  }

  protected go(patch: Partial<ListState>): void {
    const n = { ...this.state(), page: 1, ...patch };
    void this.router.navigate([], { relativeTo: this.route, queryParams: { durum: n.status ?? null, kapsam: n.scope === 'all' ? 'tumu' : null, sayfa: n.page > 1 ? n.page : null } });
  }
  protected goPage(p: number): void { this.go({ page: Math.min(Math.max(1, p), this.totalPages()) }); }

  /** Own request whose updatedAt is newer than the last one opened in this session. */
  protected unseen(i: SupportRequestSummary): boolean {
    const s = this.seen[i.supportRequestId];
    return i.isOwn && s !== undefined && s < i.updatedAt;
  }
  private readSeen(): Record<string, string> {
    try { return JSON.parse(sessionStorage.getItem(SEEN_KEY) ?? '{}') as Record<string, string>; } catch { return {}; }
  }
}
