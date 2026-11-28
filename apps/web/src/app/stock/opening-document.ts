import { Component, DestroyRef, ElementRef, HostListener, Injector, OnInit, afterNextRender, computed, effect, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { formatDateTime, formatTime } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { CancelDraftDialogComponent, ConfirmPostDialogComponent } from './opening-dialogs';
import {
  DraftRow,
  LOC_LABEL,
  OPENING_LOCS,
  OpeningLoc,
  cellText,
  parseCell,
  rowsFromLines,
  summarizeRows,
} from './opening-draft';
import { OpeningDraftStore, inputId } from './opening-store';
import { OpeningStatusBadgeComponent } from './opening-status-badge';

@Component({
  selector: 'app-opening-document',
  imports: [RouterLink, OpeningStatusBadgeComponent, ConfirmPostDialogComponent, CancelDraftDialogComponent],
  providers: [OpeningDraftStore],
  templateUrl: './opening-document.html',
})
export class OpeningDocumentComponent implements OnInit {
  protected readonly store = inject(OpeningDraftStore);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly errSummary = viewChild<ElementRef<HTMLElement>>('errSummary');

  protected readonly locs = OPENING_LOCS;
  protected readonly locLabel = LOC_LABEL;
  protected readonly skeletonRows = [1, 2, 3, 4, 5];
  protected readonly formatDateTime = formatDateTime;
  protected readonly formatTime = formatTime;
  protected readonly formatQuantity = formatQuantity;
  protected readonly cellText = cellText;
  protected readonly copied = signal<'ok' | 'fail' | null>(null);

  private param = '';

  protected readonly foundLookup = computed(() => {
    const lookup = this.store.lookup();
    return lookup.state === 'found' ? lookup : null;
  });
  protected readonly entryUnit = computed(() => this.foundLookup()?.variant.unit.name ?? null);
  protected readonly entryFractional = computed(() => this.foundLookup()?.variant.unit.allowsFractionalQuantity ?? true);
  protected readonly errorRowCount = computed(() => new Set(this.store.visibleErrors().map((e) => e.variantId)).size);
  /** The confirmation always describes the saved server document, not the local sheet. */
  protected readonly postSummary = computed(() => summarizeRows(rowsFromLines(this.store.document()?.lines ?? [])));

  constructor() {
    // First save of a new draft: swap /yeni for the real id without recreating the page (same route config).
    effect(() => {
      const id = this.store.documentId();
      if (id !== null && this.param === 'yeni') {
        this.param = String(id);
        void this.router.navigate(['/stok/acilis', id], { replaceUrl: true });
      }
    });
    // After posting, the success alert's heading takes focus.
    effect(() => {
      if (this.store.notice()?.kind === 'posted') {
        afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('#post-notice-title')?.focus(), { injector: this.injector });
      }
    });
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const param = map.get('openingBalanceId') ?? '';
      const savedHere = param !== 'yeni' && String(this.store.documentId()) === param;
      this.param = param;
      if (!savedHere) {
        // "Açılış belgesine ekle" from the product page: /stok/acilis/yeni?varyant=<id> prefills the Varyant No field only.
        const prefill = param === 'yeni' ? this.route.snapshot.queryParamMap.get('varyant') : null;
        void this.store.open(param).then(() => { if (prefill && /^[1-9]\d{0,9}$/.test(prefill)) this.store.setEntryVid(prefill); });
      }
    });
  }

  hasUnsaved(): boolean {
    return this.store.dirty();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.store.dirty()) event.preventDefault();
  }

  protected reload(): void {
    void this.store.open(this.param);
  }

  protected display(row: DraftRow, loc: OpeningLoc): string {
    const parsed = parseCell(row, loc);
    return parsed.kind === 'ok' ? formatQuantity(parsed.canonical) : '–';
  }

  protected qId(row: DraftRow, loc: OpeningLoc): string {
    return inputId(row.variantId, loc);
  }

  protected rowHasError(row: DraftRow): boolean {
    return OPENING_LOCS.some((loc) => !!this.store.cellError(row.variantId, loc));
  }

  protected isRowBlocked(row: DraftRow): boolean {
    return OPENING_LOCS.some((loc) => this.store.isBlocked(row.variantId, loc));
  }

  // ---- actions ---------------------------------------------------------------------------
  protected async onSave(): Promise<void> {
    this.afterAttempt(await this.store.save());
  }

  protected async onPost(): Promise<void> {
    this.afterAttempt(await this.store.requestPost());
  }

  /** A failed attempt with errors on screen moves focus to the error summary. */
  private afterAttempt(ok: boolean): void {
    if (!ok && this.store.visibleErrorCount() > 0) {
      afterNextRender(() => this.errSummary()?.nativeElement.focus(), { injector: this.injector });
    }
  }

  protected async onAdd(event: Event): Promise<void> {
    event.preventDefault();
    if (this.store.lineLimitReached()) return;
    if (await this.store.addEntry()) this.focusAfterRender('#e-vid');
  }

  protected async onVidEnter(event: Event): Promise<void> {
    event.preventDefault();
    if (await this.store.resolveEntry()) this.focusAfterRender('#e-s');
  }

  protected onRemove(variantId: number, index: number): void {
    const rows = this.store.rows();
    const next = rows[index + 1] ?? null;
    this.store.removeRow(variantId);
    this.focusAfterRender(next ? `#${inputId(next.variantId, 'SHELF_AREA')}` : '#e-vid');
  }

  protected goToRow(variantId: number): void {
    this.focusAfterRender(`#${inputId(variantId, 'SHELF_AREA')}, #r-${variantId}`);
  }

  protected focusInput(event: Event, id: string): void {
    event.preventDefault();
    this.host.nativeElement.querySelector<HTMLElement>(`#${id}`)?.focus();
  }

  protected async copyRows(): Promise<void> {
    this.copied.set((await this.store.copyRows()) ? 'ok' : 'fail');
  }

  private focusAfterRender(selector: string): void {
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus(), { injector: this.injector });
  }
}
