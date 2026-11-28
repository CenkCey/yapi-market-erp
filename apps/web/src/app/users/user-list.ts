import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, Role, UserDetail } from '@yapi/shared-client';
import { formatDateTime } from '../core/format';
import { ROLE_LABELS, roleLabel, sortRoles } from '../core/roles';
import { SessionService } from '../core/session.service';
import { UserCreateDialogComponent } from './user-create-dialog';
import { KNOWN_ROLES, SORT_LABELS, SORT_PARAMS, USER_PAGE_SIZE, describeUserFailure, initials, userTint } from './user-common';

type Lane = 'aktif' | 'pasif' | 'tumu';
const DAY = new Intl.DateTimeFormat('tr-TR', { day: 'numeric', month: 'short', year: 'numeric' });

/** `/yonetim/kullanicilar`: user directory (W16a-1). Users.Manage is a UI hint; the API is authoritative. */
@Component({ selector: 'app-user-list', imports: [RouterLink, UserCreateDialogComponent], templateUrl: './user-list.html' })
export class UserListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private searchTimer: ReturnType<typeof setTimeout> | undefined;

  protected readonly sortLabels = SORT_LABELS;
  protected readonly roleOptions = KNOWN_ROLES;
  protected readonly roleLabels = ROLE_LABELS;
  protected readonly roleLabel = roleLabel;
  protected readonly sortRoles = sortRoles;
  protected readonly initials = initials;
  protected readonly tint = userTint;
  protected readonly formatDateTime = formatDateTime;
  protected readonly pageSize = USER_PAGE_SIZE;
  protected readonly day = (iso: string) => DAY.format(new Date(iso));

  protected readonly meId = computed(() => this.session.currentUser()?.userId);
  /** No Users.Manage: forbidden state without an API call. */
  protected readonly allowed = computed(() => !!this.session.currentUser()?.permissions.includes('Users.Manage'));

  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly failureMessage = signal('');
  protected readonly forbidden = signal(false);
  protected readonly items = signal<UserDetail[]>([]);
  protected readonly totalCount = signal(0);
  protected readonly lane = signal<Lane>('aktif');
  protected readonly sort = signal('kullanici');
  protected readonly role = signal('');
  protected readonly query = signal('');
  protected readonly page = signal(1);
  protected readonly invalidParam = signal(false);
  protected readonly creating = signal(false);
  protected readonly notice = signal<string | null>(null);
  protected readonly highlightId = signal<string | null>(null);
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / USER_PAGE_SIZE)));
  protected readonly filtered = computed(() => this.query() !== '' || this.role() !== '' || this.lane() !== 'aktif');

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => clearTimeout(this.searchTimer));
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((q) => {
      const durum = q.get('durum');
      const sirala = q.get('sirala');
      const rol = q.get('rol');
      const sayfa = q.get('sayfa');
      const ara = (q.get('ara') ?? '').trim().slice(0, 100);
      const goodPage = sayfa !== null && /^[1-9]\d{0,5}$/.test(sayfa);
      const invalid =
        (durum !== null && !['aktif', 'pasif', 'tumu'].includes(durum)) ||
        (sirala !== null && !(sirala in SORT_PARAMS)) ||
        (rol !== null && !KNOWN_ROLES.includes(rol)) ||
        (sayfa !== null && !goodPage);
      this.lane.set(durum === 'pasif' || durum === 'tumu' ? durum : 'aktif');
      this.sort.set(sirala !== null && sirala in SORT_PARAMS ? sirala : 'kullanici');
      this.role.set(rol !== null && KNOWN_ROLES.includes(rol) ? rol : '');
      this.query.set(ara);
      this.page.set(goodPage ? Number(sayfa) : 1);
      this.invalidParam.set(invalid);
      this.creating.set(q.get('yeni') === '1' && this.allowed());
      void this.load();
    });
  }

  protected async load(): Promise<void> {
    const seq = ++this.seq;
    if (!this.allowed()) {
      this.forbidden.set(true);
      this.failureMessage.set('Bu sayfayı görüntüleme yetkiniz yok.');
      this.state.set('error');
      return;
    }
    this.forbidden.set(false);
    this.state.set('loading');
    try {
      const lane = this.lane();
      const r = await this.api.listUsers({
        page: this.page(), pageSize: USER_PAGE_SIZE, sort: SORT_PARAMS[this.sort()],
        ...(lane === 'tumu' ? {} : { isActive: lane === 'aktif' }),
        ...(this.role() ? { role: this.role() as Role } : {}),
        ...(this.query() ? { q: this.query() } : {}),
      });
      if (seq !== this.seq) return;
      this.items.set(r.items);
      this.totalCount.set(r.totalCount);
      this.state.set('ready');
    } catch (error) {
      if (seq !== this.seq) return;
      const f = describeUserFailure(error);
      this.forbidden.set(f.kind === 'forbidden');
      this.failureMessage.set(f.kind === 'forbidden' ? 'Bu sayfayı görüntüleme yetkiniz yok.' : 'Kullanıcılar yüklenemedi.');
      this.state.set('error');
    }
  }

  protected nav(params: Record<string, string | null>): void {
    void this.router.navigate([], { queryParams: params, queryParamsHandling: 'merge', replaceUrl: true });
  }

  protected setLane(lane: Lane): void { this.nav({ durum: lane === 'aktif' ? null : lane, sayfa: null }); }
  protected setSort(v: string): void { this.nav({ sirala: v === 'kullanici' ? null : v, sayfa: null }); }
  protected setRole(v: string): void { this.nav({ rol: v || null, sayfa: null }); }
  protected goToPage(p: number): void { this.nav({ sayfa: p <= 1 ? null : String(Math.min(p, this.totalPages())) }); }
  protected clearFilters(): void { this.nav({ ara: null, durum: null, rol: null, sayfa: null }); }

  /** Debounced 300 ms, trimmed; empty is not sent. */
  protected onSearch(value: string): void {
    clearTimeout(this.searchTimer);
    this.searchTimer = setTimeout(() => this.nav({ ara: value.trim() === '' ? null : value.trim().slice(0, 100), sayfa: null }), 300);
  }

  protected onLaneKey(event: KeyboardEvent): void {
    const order: Lane[] = ['aktif', 'pasif', 'tumu'];
    const d = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : event.key === 'ArrowLeft' || event.key === 'ArrowUp' ? -1 : 0;
    if (!d) return;
    event.preventDefault();
    this.setLane(order[(order.indexOf(this.lane()) + d + 3) % 3]);
  }

  protected openCreate(): void { this.nav({ yeni: '1' }); }

  protected onCreated(user: UserDetail): void {
    this.notice.set(`${user.displayName} oluşturuldu. İlk şifreyi kullanıcıya güvenli biçimde iletin; kullanıcı ilk girişte değiştirecek.`);
    setTimeout(() => this.notice.set(null), 8000);
    this.highlightId.set(user.userId);
    setTimeout(() => this.highlightId.set(null), 1500);
    // After create: Aktif lane, newest first unless the user chose a sort, no filters that would hide the new row.
    this.nav({ yeni: null, durum: null, rol: null, ara: null, sayfa: null, ...(this.route.snapshot.queryParamMap.has('sirala') ? {} : { sirala: 'yeni' }) });
  }

  protected onCreateClosed(searchFor: string | null): void {
    this.nav({ yeni: null, ...(searchFor ? { ara: searchFor, durum: 'tumu' } : {}) });
  }

  protected open(user: UserDetail, event: Event): void {
    if ((event.target as HTMLElement).closest('a,button')) return;
    void this.router.navigate(['/yonetim/kullanicilar', user.userId]);
  }
}
