import { Injectable, computed, inject, signal } from '@angular/core';
import { ApiClient, ApiError, NetworkError, OpeningBalance, ProductVariantDetail, newIdempotencyKey, parseVariantId } from '@yapi/shared-client';
import { describeFailure, Failure } from '../core/error-messages';
import { formatDateTime, formatTime } from '../core/format';
import { SessionService } from '../core/session.service';
import {
  DraftRow,
  LOC_LABEL,
  LineSlot,
  MAX_LINES,
  OPENING_LOCS,
  OpeningLoc,
  addRow,
  cellKey,
  countChanges,
  localErrors,
  mapServerErrors,
  parseCell,
  removeRow,
  rowsFromLines,
  setCell,
  snapshotOf,
  summarizeRows,
  toLineInputs,
  toTsv,
} from './opening-draft';
import { parseQuantityInput } from './opening-quantity';

export type DocState = 'loading' | 'ready' | 'invalid' | 'notfound' | 'error';

export type Notice =
  | { kind: 'stale'; changes: number }
  | { kind: 'invalid-state'; message: string }
  | { kind: 'exists'; count: number }
  | { kind: 'busy'; retry: 'save' | 'cancel' }
  | { kind: 'network'; message: string; retry: 'save' | 'cancel' }
  | { kind: 'forbidden' }
  | { kind: 'generic'; message: string }
  | { kind: 'posted'; id: number; count: number; at: string }
  | { kind: 'cancelled'; id: number };

export type Lookup =
  | { state: 'idle' }
  | { state: 'loading' }
  | { state: 'invalid' }
  | { state: 'notfound' }
  | { state: 'error'; message: string }
  | { state: 'found'; variant: ProductVariantDetail; duplicate: boolean };

export interface PostDialog {
  /** One Idempotency-Key per dialog, reused on every retry (503, network loss). */
  key: string;
  phase: 'idle' | 'busy' | 'error';
  error: string | null;
  retryReady: boolean;
}

export interface ErrorEntry {
  variantId: number;
  /** Id of the input to focus. */
  inputId: string;
  label: string;
  message: string;
  visible: boolean;
}

export const inputId = (variantId: number, loc: OpeningLoc): string => `q-${variantId}-${loc === 'SHELF_AREA' ? 's' : 'w'}`;

export const GENERIC_MESSAGE = 'Beklenmeyen bir hata oluştu. Sayfayı yenileyin.';
export const BUSY_MESSAGE = 'Sunucu şu an yoğun, hiçbir şey kaydedilmedi. Aynı işlemi güvenle tekrar deneyebilirsiniz; iki kez yazılmaz.';
export const POST_NETWORK_MESSAGE = 'Bağlantı koptu. İşlem tamamlanmış olabilir. Tekrar dene güvenlidir; iki kez yazılmaz.';
const SAVE_NETWORK_MESSAGE = 'Bağlantı koptu. Değişiklikleriniz kaydedilmemiş olabilir. Tekrar deneyin.';
const ID_PATTERN = /^\d{1,16}$/;

/** State and flows of one opening-balance document page (editor, post and cancel). Provided per component. */
@Injectable()
export class OpeningDraftStore {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  /** Pause before the silent 503 retry and before "Tekrar dene" enables (tests set 0). */
  retryDelayMs = 1000;

  readonly state = signal<DocState>('loading');
  readonly failure = signal<Failure | null>(null);
  readonly document = signal<OpeningBalance | null>(null);
  readonly rows = signal<DraftRow[]>([]);
  readonly notice = signal<Notice | null>(null);
  readonly pending = signal<null | 'save' | 'post' | 'cancel'>(null);
  readonly savedAt = signal<Date | null>(null);
  readonly postDialog = signal<PostDialog | null>(null);
  readonly cancelOpen = signal(false);
  /** Sheet is read-only after a 403 on a write, whatever the permission hint says. */
  readonly forbidden = signal(false);

  private etag: string | null = null;
  private readonly baseline = signal<Map<string, string>>(new Map());
  private readonly touched = signal<ReadonlySet<string>>(new Set());
  private readonly submitted = signal(false);
  private readonly serverCells = signal<ReadonlyMap<string, string>>(new Map());
  private readonly serverRows = signal<ReadonlyMap<number, string>>(new Map());
  private readonly serverGeneral = signal<string[]>([]);
  private readonly conflicts = signal<ReadonlySet<string>>(new Set());
  private lastRetry: (() => Promise<unknown>) | null = null;
  private loadSeq = 0;

  // ---- entry bar -------------------------------------------------------------------------
  readonly entryVid = signal('');
  readonly entryShelf = signal('');
  readonly entryWarehouse = signal('');
  readonly lookup = signal<Lookup>({ state: 'idle' });
  readonly entryErrors = signal<{ shelf?: string; warehouse?: string; general?: string }>({});
  private lookupSeq = 0;

  // ---- derived ---------------------------------------------------------------------------
  readonly documentId = computed(() => this.document()?.openingBalanceId ?? null);
  readonly status = computed(() => this.document()?.status ?? 'DRAFT');
  readonly canPost = computed(() => !!this.session.currentUser()?.permissions.includes('OpeningBalance.Post'));
  /** UI convenience only; the backend authorises every write. */
  readonly editable = computed(() => this.canPost() && !this.forbidden() && this.status() === 'DRAFT');
  readonly summary = computed(() => summarizeRows(this.rows()));
  readonly changes = computed(() => countChanges(this.baseline(), this.rows()));
  readonly dirty = computed(() => this.editable() && this.changes() > 0);
  readonly lineLimitReached = computed(() => this.summary().lines >= MAX_LINES);
  readonly blockedCount = computed(() => this.conflicts().size);
  readonly generalErrors = this.serverGeneral.asReadonly();

  private readonly local = computed(() => localErrors(this.rows()));

  readonly errorEntries = computed<ErrorEntry[]>(() => {
    const local = this.local();
    const server = this.serverCells();
    const serverRows = this.serverRows();
    const touched = this.touched();
    const submitted = this.submitted();
    const out: ErrorEntry[] = [];
    for (const row of this.rows()) {
      for (const loc of OPENING_LOCS) {
        const key = cellKey(row.variantId, loc);
        const message = server.get(key) ?? local.cells.get(key);
        if (message) {
          out.push({ variantId: row.variantId, inputId: inputId(row.variantId, loc), label: `${row.name} · ${LOC_LABEL[loc]}`, message, visible: server.has(key) || submitted || touched.has(key) });
        }
      }
      const rowMessage = serverRows.get(row.variantId) ?? local.rows.get(row.variantId);
      if (rowMessage) {
        out.push({ variantId: row.variantId, inputId: inputId(row.variantId, 'SHELF_AREA'), label: row.name, message: rowMessage, visible: serverRows.has(row.variantId) || submitted });
      }
    }
    return out;
  });
  readonly visibleErrors = computed(() => this.errorEntries().filter((e) => e.visible));
  /** Visible errors plus list-level server messages: what the error summary counts. */
  readonly visibleErrorCount = computed(() => this.visibleErrors().length + this.serverGeneral().length);
  readonly warningCount = computed(() => this.summary().inactive.length + this.blockedCount());

  /** Why "Kesinleştir…" is not available (shown next to the button); null when it is. */
  readonly blockReason = computed<string | null>(() => {
    const errors = this.errorEntries().length + this.serverGeneral().length;
    const blocked = this.blockedCount();
    if (errors > 0 || blocked > 0) {
      const parts = [errors > 0 ? `${errors} hatayı düzeltin` : '', blocked > 0 ? `daha önce açılmış ${blocked} konumu temizleyin` : ''].filter(Boolean);
      const text = parts.join(' ve ');
      return `Önce ${text}.`;
    }
    const lines = this.summary().lines;
    if (lines === 0) return 'Kesinleştirmek için en az bir miktar girin.';
    if (lines > MAX_LINES) return `Bir belgede en fazla ${MAX_LINES} satır olabilir.`;
    return null;
  });

  cellError(variantId: number, loc: OpeningLoc): string | null {
    const key = cellKey(variantId, loc);
    const server = this.serverCells().get(key);
    if (server) return server;
    const local = this.local().cells.get(key);
    return local && (this.submitted() || this.touched().has(key)) ? local : null;
  }

  rowError(variantId: number): string | null {
    const server = this.serverRows().get(variantId);
    if (server) return server;
    return this.submitted() ? (this.local().rows.get(variantId) ?? null) : null;
  }

  isBlocked(variantId: number, loc: OpeningLoc): boolean {
    return this.conflicts().has(cellKey(variantId, loc));
  }

  // ---- loading ---------------------------------------------------------------------------
  /** `param` is the route value: "yeni" (no server document yet) or the document id. */
  async open(param: string): Promise<void> {
    this.resetSheet();
    this.document.set(null);
    this.etag = null;
    if (param === 'yeni') {
      this.state.set('ready');
      return;
    }
    const id = ID_PATTERN.test(param) ? Number(param) : 0;
    if (!Number.isSafeInteger(id) || id < 1) {
      this.state.set('invalid');
      return;
    }
    await this.load(id);
  }

  async load(id = this.documentId() ?? 0): Promise<void> {
    const seq = ++this.loadSeq;
    this.state.set('loading');
    this.failure.set(null);
    try {
      const result = await this.api.getOpeningBalance(id);
      if (seq !== this.loadSeq) return;
      this.adopt(result.value, result.etag);
      this.state.set('ready');
    } catch (error) {
      if (seq !== this.loadSeq) return;
      if (error instanceof ApiError && error.status === 404) {
        this.state.set('notfound');
        return;
      }
      this.failure.set(describeFailure(error));
      this.state.set('error');
    }
  }

  /** Replaces the local sheet with the server document (also the baseline). */
  private adopt(document: OpeningBalance, etag: string): void {
    this.document.set(document);
    this.etag = etag;
    const rows = rowsFromLines(document.lines);
    this.rows.set(rows);
    this.baseline.set(snapshotOf(rows));
    this.resetErrors();
  }

  private resetSheet(): void {
    this.rows.set([]);
    this.baseline.set(new Map());
    this.resetErrors();
    this.notice.set(null);
    this.postDialog.set(null);
    this.cancelOpen.set(false);
    this.pending.set(null);
    this.forbidden.set(false);
    this.savedAt.set(null);
  }

  private resetErrors(): void {
    this.touched.set(new Set());
    this.submitted.set(false);
    this.serverCells.set(new Map());
    this.serverRows.set(new Map());
    this.serverGeneral.set([]);
    this.conflicts.set(new Set());
  }

  /** "Güncel hali yükle" after STALE_VERSION: drops local edits. */
  async reloadLatest(): Promise<void> {
    const id = this.documentId();
    if (id === null) return;
    this.notice.set(null);
    await this.load(id);
  }

  async copyRows(): Promise<boolean> {
    try {
      await navigator.clipboard.writeText(toTsv(this.rows()));
      return true;
    } catch {
      return false;
    }
  }

  // ---- sheet editing ---------------------------------------------------------------------
  setCellText(variantId: number, loc: OpeningLoc, text: string): void {
    this.rows.update((rows) => setCell(rows, variantId, loc, text));
    this.dropServerCell(cellKey(variantId, loc));
    this.dropServerRow(variantId);
  }

  touch(variantId: number, loc: OpeningLoc): void {
    this.touched.update((set) => new Set(set).add(cellKey(variantId, loc)));
  }

  /** Clears a cell (also lifts a "already opened" mark on it). */
  clearCell(variantId: number, loc: OpeningLoc): void {
    this.setCellText(variantId, loc, '');
    this.conflicts.update((set) => {
      const next = new Set(set);
      next.delete(cellKey(variantId, loc));
      return next;
    });
  }

  removeRow(variantId: number): void {
    this.rows.update((rows) => removeRow(rows, variantId));
    for (const loc of OPENING_LOCS) {
      this.dropServerCell(cellKey(variantId, loc));
      this.conflicts.update((set) => {
        const next = new Set(set);
        next.delete(cellKey(variantId, loc));
        return next;
      });
    }
    this.dropServerRow(variantId);
  }

  private dropServerCell(key: string): void {
    if (this.serverCells().has(key)) {
      this.serverCells.update((map) => {
        const next = new Map(map);
        next.delete(key);
        return next;
      });
    }
  }

  private dropServerRow(variantId: number): void {
    if (this.serverRows().has(variantId)) {
      this.serverRows.update((map) => {
        const next = new Map(map);
        next.delete(variantId);
        return next;
      });
    }
  }

  // ---- entry bar -------------------------------------------------------------------------
  setEntryVid(text: string): void {
    this.entryVid.set(text);
    this.lookupSeq++;
    this.inflight = null;
    this.entryErrors.set({});
    this.lookup.set({ state: 'idle' });
  }

  /** Looks the typed Varyant No up (GET /variants/{id}); resolves to the variant when the row can be added. */
  async resolveEntry(): Promise<ProductVariantDetail | null> {
    const text = this.entryVid().trim();
    if (text === '') {
      this.lookup.set({ state: 'idle' });
      return null;
    }
    const current = this.lookup();
    if (current.state === 'found') return current.duplicate ? null : current.variant;
    const id = parseVariantId(text);
    if (id === null) {
      this.lookup.set({ state: 'invalid' });
      return null;
    }
    // Enter and blur both ask: share the one request in flight for this id.
    if (this.inflight?.id === id) return this.inflight.promise;
    const seq = ++this.lookupSeq;
    this.lookup.set({ state: 'loading' });
    const promise = this.fetchVariant(id, seq);
    this.inflight = { id, promise };
    return promise;
  }

  private inflight: { id: number; promise: Promise<ProductVariantDetail | null> } | null = null;

  private async fetchVariant(id: number, seq: number): Promise<ProductVariantDetail | null> {
    try {
      const variant = await this.api.getVariant(id);
      if (seq !== this.lookupSeq) return null;
      const duplicate = this.rows().some((r) => r.variantId === variant.variantId);
      this.lookup.set({ state: 'found', variant, duplicate });
      return duplicate ? null : variant;
    } catch (error) {
      if (seq !== this.lookupSeq) return null;
      this.lookup.set(error instanceof ApiError && error.status === 404 ? { state: 'notfound' } : { state: 'error', message: describeFailure(error).message });
      return null;
    } finally {
      if (seq === this.lookupSeq) this.inflight = null;
    }
  }

  /** Typing in an entry quantity field; an error already shown is re-checked live so it clears once fixed. */
  setEntryQuantity(loc: OpeningLoc, text: string): void {
    (loc === 'SHELF_AREA' ? this.entryShelf : this.entryWarehouse).set(text);
    const field = loc === 'SHELF_AREA' ? 'shelf' : 'warehouse';
    const lookup = this.lookup();
    if (this.entryErrors()[field] && lookup.state === 'found') {
      const parsed = parseQuantityInput(text, lookup.variant.unit);
      this.entryErrors.update((e) => ({ ...e, [field]: parsed.kind === 'error' ? parsed.message : undefined, general: undefined }));
    }
  }

  /** Adds the typed variant as a row. Returns false when something needs the user's attention (state shows what). */
  async addEntry(): Promise<boolean> {
    const variant = await this.resolveEntry();
    if (!variant) return false;
    const shelf = parseQuantityInput(this.entryShelf(), variant.unit);
    const warehouse = parseQuantityInput(this.entryWarehouse(), variant.unit);
    const errors: { shelf?: string; warehouse?: string; general?: string } = {};
    if (shelf.kind === 'error') errors.shelf = shelf.message;
    if (warehouse.kind === 'error') errors.warehouse = warehouse.message;
    if (shelf.kind === 'empty' && warehouse.kind === 'empty') errors.general = 'En az bir konum için miktar girin. Boş bırakılan konum açılmaz.';
    const adding = (shelf.kind === 'ok' ? 1 : 0) + (warehouse.kind === 'ok' ? 1 : 0);
    if (this.summary().lines + adding > MAX_LINES) errors.general = `Bir belgede en fazla ${MAX_LINES} satır olabilir.`;
    this.entryErrors.set(errors);
    if (Object.keys(errors).length > 0) return false;
    const added = addRow(this.rows(), {
      variantId: variant.variantId,
      sku: variant.sku,
      name: variant.productFamily.name,
      unit: variant.unit,
      isActive: variant.isActive,
      shelf: this.entryShelf().trim(),
      warehouse: this.entryWarehouse().trim(),
    });
    this.rows.set(added.rows);
    this.entryVid.set('');
    this.entryShelf.set('');
    this.entryWarehouse.set('');
    this.entryErrors.set({});
    this.lookup.set({ state: 'idle' });
    return true;
  }

  // ---- save ------------------------------------------------------------------------------
  /** Create on first save, otherwise PUT lines with If-Match. Returns true when the server has exactly the local sheet. */
  async save(): Promise<boolean> {
    if (this.pending() !== null || !this.editable()) return false;
    this.submitted.set(true);
    this.notice.set(null);
    const { lines, slots } = toLineInputs(this.rows());
    if (this.errorEntries().length > 0 || lines.length === 0 || lines.length > MAX_LINES) {
      if (lines.length === 0 && this.errorEntries().length === 0) this.serverGeneral.set(['Kaydedilecek miktar yok. En az bir satırda miktar girin.']);
      else if (lines.length > MAX_LINES) this.serverGeneral.set([`Bir belgede en fazla ${MAX_LINES} satır olabilir.`]);
      return false;
    }
    this.serverGeneral.set([]);
    const snapshot = snapshotOf(this.rows());
    this.pending.set('save');
    this.lastRetry = () => this.save();
    try {
      const id = this.documentId();
      const result =
        id === null
          ? await this.withBusyRetry(() => this.api.createOpeningBalance(lines))
          : await this.withBusyRetry(() => this.api.replaceOpeningBalanceLines(id, lines, this.etag ?? ''));
      this.document.set(result.value);
      this.etag = result.etag;
      this.baseline.set(snapshot);
      this.serverCells.set(new Map());
      this.serverRows.set(new Map());
      this.savedAt.set(new Date());
      return true;
    } catch (error) {
      await this.handleWriteError(error, 'save', slots);
      return false;
    } finally {
      this.pending.set(null);
    }
  }

  // ---- post ------------------------------------------------------------------------------
  /** "Kesinleştir…": saves a dirty draft first, then opens the confirmation built from the saved document. */
  async requestPost(): Promise<boolean> {
    if (this.pending() !== null || !this.editable()) return false;
    this.submitted.set(true);
    if (this.blockReason() !== null) return false;
    if (this.documentId() === null || this.dirty()) {
      if (!(await this.save())) return false;
    }
    this.postDialog.set({ key: newIdempotencyKey(), phase: 'idle', error: null, retryReady: true });
    return true;
  }

  closePostDialog(): void {
    if (this.postDialog()?.phase !== 'busy') this.postDialog.set(null);
  }

  /** Posts with the dialog's key. A retry after 503 or a network loss reuses the same key. */
  async confirmPost(): Promise<void> {
    const dialog = this.postDialog();
    const id = this.documentId();
    if (!dialog || dialog.phase === 'busy' || id === null) return;
    this.postDialog.set({ ...dialog, phase: 'busy', error: null, retryReady: false });
    this.pending.set('post');
    try {
      const result = await this.withBusyRetry(() => this.api.postOpeningBalance(id, this.etag ?? '', dialog.key));
      this.postDialog.set(null);
      this.adopt(result.value, result.etag);
      this.notice.set({ kind: 'posted', id, count: result.value.lines.length, at: formatTime(new Date()) });
    } catch (error) {
      if (error instanceof ApiError && error.code === 'SERVICE_BUSY') {
        this.postDialog.set({ ...dialog, phase: 'error', error: BUSY_MESSAGE, retryReady: false });
        this.enableRetryLater(dialog.key);
      } else if (error instanceof NetworkError) {
        this.postDialog.set({ ...dialog, phase: 'error', error: POST_NETWORK_MESSAGE, retryReady: true });
      } else {
        this.postDialog.set(null);
        await this.handleWriteError(error, 'post', []);
      }
    } finally {
      this.pending.set(null);
    }
  }

  private enableRetryLater(key: string): void {
    setTimeout(() => {
      const dialog = this.postDialog();
      if (dialog?.key === key && dialog.phase === 'error') this.postDialog.set({ ...dialog, retryReady: true });
    }, this.retryDelayMs);
  }

  // ---- cancel ----------------------------------------------------------------------------
  requestCancel(): void {
    if (this.pending() === null && this.editable() && this.documentId() !== null) this.cancelOpen.set(true);
  }

  closeCancelDialog(): void {
    if (this.pending() !== 'cancel') this.cancelOpen.set(false);
  }

  async confirmCancel(): Promise<void> {
    const id = this.documentId();
    if (id === null || this.pending() !== null) return;
    this.pending.set('cancel');
    this.notice.set(null);
    this.lastRetry = () => this.confirmCancel();
    try {
      const result = await this.withBusyRetry(() => this.api.cancelOpeningBalance(id, this.etag ?? ''));
      this.cancelOpen.set(false);
      this.adopt(result.value, result.etag);
      this.notice.set({ kind: 'cancelled', id });
    } catch (error) {
      this.cancelOpen.set(false);
      await this.handleWriteError(error, 'cancel', []);
    } finally {
      this.pending.set(null);
    }
  }

  /** "Tekrar dene" on a busy / network banner. */
  async retryNotice(): Promise<void> {
    const retry = this.lastRetry;
    this.notice.set(null);
    if (retry) await retry();
  }

  // ---- errors ----------------------------------------------------------------------------
  /** One silent retry after Retry-After when the server answers 503 SERVICE_BUSY (nothing was committed). */
  private async withBusyRetry<T>(operation: () => Promise<T>): Promise<T> {
    try {
      return await operation();
    } catch (error) {
      if (!(error instanceof ApiError) || error.code !== 'SERVICE_BUSY') throw error;
      const wait = Math.min(error.retryAfterSeconds ?? 1, 5) * this.retryDelayMs;
      await new Promise((resolve) => setTimeout(resolve, wait));
      return operation();
    }
  }

  private async handleWriteError(error: unknown, op: 'save' | 'post' | 'cancel', slots: readonly LineSlot[]): Promise<void> {
    if (error instanceof NetworkError) {
      this.notice.set({ kind: 'network', message: SAVE_NETWORK_MESSAGE, retry: op === 'cancel' ? 'cancel' : 'save' });
      return;
    }
    if (!(error instanceof ApiError)) {
      this.notice.set({ kind: 'generic', message: GENERIC_MESSAGE });
      return;
    }
    switch (error.code) {
      case 'STALE_VERSION':
        this.notice.set({ kind: 'stale', changes: this.changes() });
        return;
      case 'INVALID_STATE_TRANSITION':
        await this.explainStateChange();
        return;
      case 'OPENING_BALANCE_EXISTS':
        this.markConflicts(error.openingBalanceConflicts);
        return;
      case 'SERVICE_BUSY':
        this.notice.set({ kind: 'busy', retry: op === 'cancel' ? 'cancel' : 'save' });
        return;
      case 'VALIDATION_FAILED': {
        const mapped = op === 'save' ? mapServerErrors(error.fieldErrors, slots) : null;
        if (mapped && !mapped.unmapped && (mapped.cells.size > 0 || mapped.rows.size > 0 || mapped.general.length > 0)) {
          this.serverCells.set(mapped.cells);
          this.serverRows.set(mapped.rows);
          this.serverGeneral.set(mapped.general);
          this.submitted.set(true);
        } else {
          this.notice.set({ kind: 'generic', message: GENERIC_MESSAGE });
        }
        return;
      }
      default:
        break;
    }
    if (error.status === 403) {
      this.forbidden.set(true);
      this.notice.set({ kind: 'forbidden' });
    } else if (error.status === 404) {
      this.state.set('notfound');
    } else {
      // 400 outside line validation, 428 and IDEMPOTENCY_KEY_REUSED are client bugs or one-off: never show the code.
      this.notice.set({ kind: 'generic', message: GENERIC_MESSAGE });
    }
  }

  /** Reads the document again and says who changed it (INVALID_STATE_TRANSITION). */
  private async explainStateChange(): Promise<void> {
    const id = this.documentId();
    if (id === null) return;
    try {
      const result = await this.api.getOpeningBalance(id);
      this.adopt(result.value, result.etag);
      const doc = result.value;
      if (doc.status === 'POSTED') {
        this.notice.set({ kind: 'invalid-state', message: `Bu belge artık taslak değil. ${formatDateTime(doc.postedAt)}'te ${doc.postedBy?.displayName ?? 'bir kullanıcı'} kesinleştirdi.` });
      } else if (doc.status === 'CANCELLED') {
        this.notice.set({ kind: 'invalid-state', message: `Bu belge artık taslak değil. ${formatDateTime(doc.cancelledAt)}'te ${doc.cancelledBy?.displayName ?? 'bir kullanıcı'} iptal etti.` });
      } else {
        this.notice.set({ kind: 'generic', message: GENERIC_MESSAGE });
      }
    } catch {
      this.notice.set({ kind: 'generic', message: GENERIC_MESSAGE });
    }
  }

  /** 409 OPENING_BALANCE_EXISTS: mark the structured conflicts (never parsed from `detail`). */
  // ApiError.openingBalanceConflicts only casts; drop elements that do not match OpeningBalanceConflict (variantId >= 1 int, location string).
  private markConflicts(conflicts: readonly unknown[]): void {
    const keys = new Set<string>();
    const valid = conflicts.filter(
      (c): c is { variantId: number; location: string } =>
        typeof c === 'object' && c !== null &&
        Number.isInteger((c as { variantId?: unknown }).variantId) && (c as { variantId: number }).variantId >= 1 &&
        typeof (c as { location?: unknown }).location === 'string',
    );
    for (const c of valid) {
      const loc = OPENING_LOCS.find((l) => l === c.location);
      const row = this.rows().find((r) => r.variantId === c.variantId);
      if (loc && row && parseCell(row, loc).kind === 'ok') keys.add(cellKey(c.variantId, loc));
    }
    this.conflicts.set(keys);
    this.notice.set({ kind: 'exists', count: keys.size });
  }
}
