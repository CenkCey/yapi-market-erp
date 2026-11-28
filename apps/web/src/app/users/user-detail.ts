import { NgTemplateOutlet } from '@angular/common';
import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, Role, UserDetail, Versioned } from '@yapi/shared-client';
import { formatDateTime } from '../core/format';
import { roleLabel, sortRoles } from '../core/roles';
import { SessionService } from '../core/session.service';
import { collectRoutePaths } from '../shell/nav.config';
import { ModalDirective } from '../stock/modal.directive';
import { RolePickerComponent } from './role-picker';
import { UserFailure, USER_ID_RE, describeUserFailure, initials, sameSet } from './user-common';
import { UserResetDialogComponent } from './user-reset-dialog';

type Card = 'profile' | 'roles' | 'status' | 'security';
type Dlg = 'reset' | 'revoke' | 'deactivate' | null;
const OWN_MANAGER = 'Kendi Yönetici rolünüzü kaldıramazsınız.';

/** `/yonetim/kullanicilar/:userId`: one user, independent cards under one ETag (W16a-3). Users.Manage is a UI hint; the API is authoritative. */
@Component({ selector: 'app-user-detail', imports: [NgTemplateOutlet, RouterLink, ModalDirective, RolePickerComponent, UserResetDialogComponent], templateUrl: './user-detail.html' })
export class UserDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;
  private userId = '';

  protected readonly roleLabel = roleLabel;
  protected readonly sortRoles = sortRoles;
  protected readonly formatDateTime = formatDateTime;
  protected readonly initials = initials;

  protected readonly meId = computed(() => this.session.currentUser()?.userId);
  protected readonly allowed = computed(() => !!this.session.currentUser()?.permissions.includes('Users.Manage'));
  protected readonly canAudit = computed(() => !!this.session.currentUser()?.permissions.includes('Audit.View') && collectRoutePaths(this.router.config).includes('/yonetim/denetim'));

  protected readonly state = signal<'loading' | 'ready' | 'missing' | 'error' | 'forbidden'>('loading');
  protected readonly user = signal<UserDetail | null>(null);
  private etag = '';
  protected readonly own = computed(() => !!this.user() && this.user()!.userId === this.meId());
  /** Server said 403 on a write: hide all action buttons for the session (W16 6.5). */
  protected readonly writeForbidden = signal(false);

  protected readonly nameDraft = signal('');
  protected readonly rolesDraft = signal<string[]>([]);
  protected readonly nameDirty = computed(() => !!this.user() && this.nameDraft().trim() !== this.user()!.displayName);
  protected readonly rolesDirty = computed(() => !!this.user() && !sameSet(this.rolesDraft(), this.user()!.roles));
  protected readonly anyDirty = computed(() => this.nameDirty() || this.rolesDirty());
  protected readonly lockedRoles = computed<Record<string, string>>(() => (this.own() ? ({ Manager: OWN_MANAGER } as Record<string, string>) : {}));

  protected readonly busy = signal<Card | 'dialog' | null>(null);
  protected readonly error = signal<{ card: Card | 'page'; failure: UserFailure; text?: string } | null>(null);
  protected readonly fieldErrors = signal<Record<string, string>>({});
  protected readonly flash = signal<{ card: Card | 'page'; text: string; kind: 'ok' | 'info' | 'warn' } | null>(null);
  protected readonly dialog = signal<Dlg>(null);
  private readonly dialogError = signal<UserFailure | null>(null);
  protected readonly dialogFailure = this.dialogError.asReadonly();

  hasUnsaved(): boolean {
    return this.anyDirty() && this.busy() === null;
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((p) => {
      this.userId = p.get('userId') ?? '';
      void this.load();
    });
  }

  // ---- loading ----

  /** Fresh GET. `replaceDrafts` drops typed values (Güncel hali yükle); otherwise dirty drafts survive. */
  protected async load(replaceDrafts = true, silent = false): Promise<boolean> {
    const seq = ++this.seq;
    if (!USER_ID_RE.test(this.userId)) {
      this.state.set('missing');
      return false;
    }
    if (!this.allowed()) {
      this.state.set('forbidden');
      return false;
    }
    if (!silent) this.state.set('loading');
    try {
      const r = await this.api.getUser(this.userId);
      if (seq !== this.seq) return false;
      this.apply(r, replaceDrafts);
      this.state.set('ready');
      return true;
    } catch (error) {
      if (seq !== this.seq) return false;
      const f = describeUserFailure(error);
      if (silent && this.user()) {
        this.error.set({ card: 'page', failure: f });
        return false;
      }
      this.state.set(f.kind === 'notFound' ? 'missing' : f.kind === 'forbidden' ? 'forbidden' : 'error');
      return false;
    }
  }

  /** 6.6: replace etag and base values; a clean draft re-syncs, a dirty draft stays. */
  private apply(r: Versioned<UserDetail>, replaceDrafts: boolean): void {
    const prev = this.user();
    const nameWasClean = !prev || this.nameDraft().trim() === prev.displayName;
    const rolesWereClean = !prev || sameSet(this.rolesDraft(), prev.roles);
    this.user.set(r.value);
    this.etag = r.etag;
    if (replaceDrafts || nameWasClean) this.nameDraft.set(r.value.displayName);
    if (replaceDrafts || rolesWereClean) this.rolesDraft.set(sortRoles(r.value.roles));
  }

  // ---- writes ----

  private begin(card: Card): void {
    this.busy.set(card);
    this.error.set(null);
    this.fieldErrors.set({});
    this.flash.set(null);
  }

  private async write(card: Card, op: () => Promise<Versioned<UserDetail>>, okText: string, kind: 'repeatable' | 'write' = 'write'): Promise<boolean> {
    this.begin(card);
    try {
      this.apply(await op(), false);
      this.flash.set({ card, text: okText, kind: 'ok' });
      return true;
    } catch (error) {
      await this.onWriteFailure(card, describeUserFailure(error, kind));
      return false;
    } finally {
      this.busy.set(null);
    }
  }

  private async onWriteFailure(card: Card, f: UserFailure): Promise<void> {
    switch (f.kind) {
      case 'invalidState': {
        await this.load(false, true);
        this.flash.set({ card, kind: 'info', text: this.user()?.isActive ? 'Kullanıcı zaten etkin.' : 'Kullanıcı zaten pasif.' });
        return;
      }
      case 'selfLockout':
        this.rolesDraft.update((r) => (r.includes('Manager') ? r : sortRoles([...r, 'Manager'])));
        break;
      case 'notFound':
        this.state.set('missing');
        return;
      case 'forbidden':
        this.writeForbidden.set(true);
        break;
      case 'validation': {
        const e: Record<string, string> = {};
        for (const k of Object.keys(f.fieldErrors)) {
          const name = (k.split('.').pop() ?? k).replace(/\[\d*\]$/, '').toLowerCase();
          if (name === 'displayname') e['displayName'] = 'Görünen adı yazın.';
          else if (name === 'roles') e['roles'] = 'En az bir rol seçin.';
        }
        this.fieldErrors.set(e);
        break;
      }
    }
    this.error.set({ card, failure: f });
    setTimeout(() => document.querySelector<HTMLElement>('[data-user-alert]')?.focus());
  }

  protected saveName(): void {
    const name = this.nameDraft().trim();
    if (!name) {
      this.fieldErrors.set({ displayName: 'Görünen adı yazın.' });
      return;
    }
    if (!this.nameDirty() || this.busy()) return;
    void this.write('profile', () => this.api.updateUser(this.userId, { displayName: name }, this.etag), 'Görünen ad kaydedildi.');
  }

  protected saveRoles(): void {
    if (this.rolesDraft().length === 0 || !this.rolesDirty() || this.busy()) return;
    void this.write('roles', () => this.api.replaceUserRoles(this.userId, { roles: this.rolesDraft() as Role[] }, this.etag), 'Roller kaydedildi.');
  }

  protected discardRoles(): void {
    this.rolesDraft.set(sortRoles(this.user()?.roles ?? []));
    this.error.set(null);
  }

  protected reactivate(): void {
    const u = this.user();
    if (!u || this.busy()) return;
    void this.write('status', () => this.api.reactivateUser(this.userId, this.etag), `${u.displayName} yeniden etkinleştirildi. Eski oturumlar kapalı kalır; kullanıcı yeniden giriş yapacak.`);
  }

  protected openDialog(d: Dlg): void {
    if (this.busy() || this.writeForbidden()) return;
    this.dialogError.set(null);
    this.dialog.set(d);
  }

  protected closeDialog(): void {
    if (this.busy() === 'dialog') return;
    this.dialog.set(null);
    this.dialogError.set(null);
  }

  protected async deactivate(): Promise<void> {
    const u = this.user();
    if (!u || this.busy()) return;
    this.busy.set('dialog');
    this.dialogError.set(null);
    try {
      this.apply(await this.api.deactivateUser(this.userId, this.etag), false);
      this.dialog.set(null);
      this.flash.set({ card: 'status', kind: 'ok', text: `${u.displayName} pasife alındı.` });
    } catch (error) {
      const f = describeUserFailure(error);
      if (f.kind === 'stale') {
        this.dialog.set(null);
        await this.load(false, true);
        this.flash.set({ card: 'page', kind: 'warn', text: 'Kullanıcı siz işlem yaparken değişti. Güncel hali yüklendi; kontrol edip tekrar deneyin.' });
      } else if (f.kind === 'invalidState') {
        this.dialog.set(null);
        await this.load(false, true);
        this.flash.set({ card: 'status', kind: 'info', text: 'Kullanıcı zaten pasif.' });
      } else if (f.kind === 'notFound') {
        this.dialog.set(null);
        this.state.set('missing');
      } else {
        if (f.kind === 'forbidden') this.writeForbidden.set(true);
        this.dialogError.set(f);
      }
    } finally {
      this.busy.set(null);
    }
  }

  protected async revoke(): Promise<void> {
    const u = this.user();
    if (!u || this.busy()) return;
    this.busy.set('dialog');
    this.dialogError.set(null);
    try {
      await this.api.revokeUserSessions(this.userId);
      this.dialog.set(null);
      this.busy.set(null);
      await this.load(false, true); // 204 carries no ETag and the stamp moved the entity ETag: clean cards re-sync, dirty drafts stay
      this.flash.set({ card: 'security', kind: 'ok', text: `${u.displayName} oturumları sonlandırıldı.` });
    } catch (error) {
      const f = describeUserFailure(error, 'repeatable');
      if (f.kind === 'notFound') {
        this.dialog.set(null);
        this.state.set('missing');
      } else {
        if (f.kind === 'forbidden') this.writeForbidden.set(true);
        this.dialogError.set(f);
      }
    } finally {
      this.busy.set(null);
    }
  }

  protected onResetDone(r: Versioned<UserDetail>): void {
    this.apply(r, false);
    this.dialog.set(null);
    this.flash.set({ card: 'security', kind: 'ok', text: `Şifre sıfırlandı. ${r.value.displayName} yeni şifreyle girecek ve ilk girişte değiştirecek.` });
  }

  // ---- stale flow ----

  protected async refreshStale(keepDraft: boolean): Promise<void> {
    const card = this.error()?.card;
    const keptName = this.nameDraft();
    const keptRoles = this.rolesDraft();
    this.error.set(null);
    if (!(await this.load(!keepDraft, true))) return;
    if (keepDraft) {
      if (card === 'profile') this.nameDraft.set(keptName);
      if (card === 'roles') this.rolesDraft.set(keptRoles);
    }
  }

  protected retry(): Promise<boolean> {
    this.error.set(null);
    return this.load(false, true);
  }

  protected back(): void {
    void this.router.navigate(['/yonetim/kullanicilar']);
  }
}
