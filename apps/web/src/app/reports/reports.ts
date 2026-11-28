import { Component, DestroyRef, ElementRef, OnInit, viewChild, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink, convertToParamMap } from '@angular/router';
import { ApiClient, SalesByGroupReport, SalesGroupItem, SalesSummaryBucket, SalesSummaryReport, ShelfCoverPage, ShelfCoverSort, TopVariantsReport } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { addDays, formatDateOnly, formatTry, storeToday } from '../core/format';
import { formatQuantity } from '../core/quantity';
import { SessionService } from '../core/session.service';
import { CsvCell, downloadCsv, num, toCsv } from './csv';
import {
  LIMITS, PRESETS, SHELF_PAGE_SIZE, belowMinimum, coverFill, coverTone, minimumTick, PresetId, VIEWS, ReportState, ReportView, apiRange, autoGranularity, compactMoney, isCanonicalReport, niceAxis, parseReportQuery,
  percent, presetOf, presetRange, rangeDays, rangeError, sumMoney, toReportParams,
} from './report-query';

const DEBOUNCE_MS = 300;
/** Chart geometry (SVG user units). */
const CHART_LEFT = 60, CHART_RIGHT = 8;
export interface ChartGeo { w: number; h: number; left: number; right: number; base: number; top: number }
/** Geometry follows the measured card width so the SVG is drawn 1:1 (no scaling, bars never shrink to pins). */
export const chartGeo = (w: number): ChartGeo => { const h = w < 600 ? 210 : 290; return { w, h, left: CHART_LEFT, right: CHART_RIGHT, base: h - 54, top: 12 }; };
const MONTH = new Intl.DateTimeFormat('tr-TR', { timeZone: 'UTC', month: 'short', year: 'numeric' });
const nextMonth = (start: string) => `${addDays(`${start.slice(0, 8)}01`, 31).slice(0, 8)}01`;

export interface Column { b: SalesSummaryBucket; i: number; x: number; w: number; y: number; h: number; running: boolean; label: string; aria: string; showLabel: boolean }

/** `/raporlar`: sales reports R1-R3 (W15a, ADR-056). Reports.View is a UI hint; the API is authoritative. */
@Component({ selector: 'app-reports', imports: [RouterLink], templateUrl: './reports.html' })
export class ReportsComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly views = VIEWS;
  protected readonly presets = PRESETS;
  protected readonly limits = LIMITS;
  protected readonly chartWidth = signal(720);
  protected readonly chart = computed(() => chartGeo(this.chartWidth()));
  private readonly wrap = viewChild<ElementRef<HTMLElement>>("wrap");
  protected readonly skeleton = [1, 2, 3, 4, 5, 6];
  protected readonly money = formatTry;
  protected readonly qty = formatQuantity;
  protected readonly pct = percent;
  protected readonly fmtDays = (n: number) => new Intl.NumberFormat('tr-TR', { maximumFractionDigits: 1 }).format(n);
  protected readonly Number = Number;
  protected readonly longDate = (s: string) => formatDateOnly(s);

  protected readonly allowed = computed(() => !!this.session.currentUser()?.permissions.includes('Reports.View'));
  protected readonly canSeeSales = computed(() => !!this.session.currentUser()?.permissions.includes('Stock.Read'));
  protected readonly today = storeToday();
  protected readonly state = signal<ReportState>(parseReportQuery(convertToParamMap({}), this.today));
  protected readonly fromDraft = signal('');
  protected readonly toDraft = signal('');
  protected readonly dateError = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly failure = signal<Failure | null>(null);
  protected readonly summary = signal<SalesSummaryReport | null>(null);
  protected readonly top = signal<TopVariantsReport | null>(null);
  protected readonly group = signal<SalesByGroupReport | null>(null);
  protected readonly cover = signal<ShelfCoverPage | null>(null);
  protected readonly coverTone = coverTone;
  protected readonly coverFill = coverFill;
  protected readonly minimumTick = minimumTick;
  protected readonly belowMinimum = belowMinimum;
  protected readonly pageSize = SHELF_PAGE_SIZE;
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil((this.cover()?.totalCount ?? 0) / SHELF_PAGE_SIZE)));
  protected readonly categories = signal<{ id: number; name: string }[] | null>(null);
  protected readonly brands = signal<{ id: number; name: string }[] | null>(null);
  /** Roving tabindex target and tooltip target of the chart. */
  protected readonly active = signal(0);
  protected readonly tip = signal<number | null>(null);
  protected readonly showAllGroups = signal(false);
  protected readonly tableOverride = signal<boolean | null>(null);
  protected readonly announce = signal('');

  protected readonly preset = computed<PresetId>(() => presetOf(this.state().range, this.today));
  protected readonly days = computed(() => rangeDays(this.state().range));
  protected readonly isDefault = computed(() => Object.values(toReportParams({ ...this.state(), view: 'ozet' }, this.today)).every((v) => v === null));
  protected readonly futureHint = computed(() => this.state().range.to > this.today);
  protected readonly hasData = computed(() => (this.state().view === 'ozet' ? this.summary() : this.state().view === 'urunler' ? this.top() : this.state().view === 'raf' ? this.cover() : this.group()) !== null);

  protected readonly axis = computed(() => {
    const max = Math.max(0, ...(this.summary()?.buckets ?? []).map((b) => Number(b.completedTotal)));
    const g = this.chart();
    const { top, ticks } = niceAxis(max);
    return ticks.map((v) => ({ v, y: g.base - ((g.base - g.top) * v) / top, label: compactMoney(v) }));
  });
  protected readonly columns = computed<Column[]>(() => {
    const s = this.summary();
    if (!s) return [];
    const max = Math.max(0, ...s.buckets.map((b) => Number(b.completedTotal)));
    const { top } = niceAxis(max);
    const n = s.buckets.length;
    const g = this.chart();
    const slot = (g.w - g.left - g.right) / Math.max(n, 1);
    const w = Math.min(28, Math.max(1, slot * 0.6));
    const every = Math.max(1, Math.ceil(n / 8));
    return s.buckets.map((b, i) => {
      const h = ((g.base - g.top) * Number(b.completedTotal)) / top;
      return {
        b, i, x: g.left + slot * i + (slot - w) / 2, w, y: g.base - h, h,
        label: this.bucketLabel(b.bucketStart, s.granularity),
        running: this.isRunning(b.bucketStart, s.granularity),
        showLabel: i % every === 0 || (i === n - 1 && i % every >= every / 2),
        aria: `${this.bucketLabel(b.bucketStart, s.granularity, true)}: ciro ${formatTry(b.completedTotal)}, ${b.completedCount} satış, ${b.cancelledCount} iptal`,
      };
    });
  });
  protected readonly hasRunning = computed(() => this.columns().some((c) => c.running));
  protected readonly hasCancelled = computed(() => !!this.summary()?.buckets.some((b) => b.cancelledCount > 0));
  protected readonly summaryEmpty = computed(() => { const t = this.summary()?.totals; return !!t && t.completedCount === 0 && t.cancelledCount === 0; });
  protected readonly edgeNote = computed(() => {
    const s = this.summary();
    return !!s && s.granularity !== 'day' && s.buckets.length > 0 && s.buckets[0].bucketStart < s.from;
  });
  protected readonly tableOpen = computed(() => this.tableOverride() ?? (this.summary()?.buckets.length ?? 0) < 40);
  protected readonly hot = computed(() => (this.tip() === null ? null : (this.columns()[this.tip()!] ?? null)));

  protected readonly topSum = computed(() => sumMoney((this.top()?.items ?? []).map((i) => i.revenue)));
  protected readonly topMax = computed(() => Math.max(0, ...(this.top()?.items ?? []).map((i) => Number(i.revenue))));
  /** Display-only share of listed revenue. */
  protected readonly shares = computed(() => {
    const items = this.group()?.items ?? [];
    const total = items.reduce((a, i) => a + Number(i.revenue), 0);
    return items.map((item) => ({ item, share: total > 0 ? Number(item.revenue) / total : 0 }));
  });
  protected readonly barRows = computed(() => (this.showAllGroups() ? this.shares() : this.shares().slice(0, 12)));

  private appliedKey: string | null = null;
  private loadSeq = 0;
  private timer: ReturnType<typeof setTimeout> | undefined;
  private optionsLoaded = false;
  private waitingForUser = false;

  constructor() {
    // A user that arrives after the first load must not leave the notice stuck.
    effect((onCleanup) => {
      const el = this.wrap()?.nativeElement;
      if (!el || typeof ResizeObserver === "undefined") return;
      const ro = new ResizeObserver(() => { const w = Math.round(el.clientWidth); if (w > 200) this.chartWidth.set(w); });
      ro.observe(el);
      onCleanup(() => ro.disconnect());
    });
    effect(() => { if (this.allowed() && untracked(() => this.waitingForUser)) untracked(() => void this.load()); });
  }
  protected readonly gran = computed(() => this.state().granularity ?? autoGranularity(this.state().range));

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => { this.loadSeq++; clearTimeout(this.timer); });
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const s = parseReportQuery(map, this.today);
      if (!isCanonicalReport(map, s, this.today)) {
        void this.router.navigate([], { relativeTo: this.route, queryParams: toReportParams(s, this.today), replaceUrl: true });
      }
      const key = JSON.stringify(s);
      if (key === this.appliedKey) return;
      const viewChanged = this.appliedKey === null || this.state().view !== s.view;
      this.appliedKey = key;
      this.state.set(s);
      this.fromDraft.set(s.range.from);
      this.toDraft.set(s.range.to);
      this.dateError.set(null);
      if (viewChanged) { this.summary.set(null); this.top.set(null); this.group.set(null); this.cover.set(null); this.showAllGroups.set(false); }
      void this.load();
    });
  }

  // ---- URL state ------------------------------------------------------------------------------

  private go(patch: Partial<ReportState>): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: toReportParams({ ...this.state(), page: 1, ...patch }, this.today) });
  }
  protected drillParams(item: SalesGroupItem): Record<string, unknown> {
    const s = this.state();
    const dim = s.dimension === 'category' ? { categoryId: item.id ?? undefined } : { brandId: item.id ?? undefined };
    return toReportParams({ ...s, view: 'urunler', categoryId: undefined, brandId: undefined, ...dim }, this.today);
  }
  protected viewParams(view: ReportView): Record<string, unknown> { return toReportParams({ ...this.state(), view }, this.today); }
  protected choosePreset(id: PresetId): void {
    if (id === 'custom') { document.getElementById('rp-from')?.focus(); return; }
    this.go({ range: presetRange(id, this.today) });
  }
  protected setGranularity(g: 'day' | 'week' | 'month'): void { this.go({ granularity: g }); }
  protected setSort(v: string): void { this.go({ sort: v === 'ciro' ? '-revenue' : '-quantity' }); }
  protected setLimit(v: string): void { this.go({ limit: Number(v) }); }
  protected setCategory(v: string): void { this.go({ categoryId: v ? Number(v) : undefined }); }
  protected setBrand(v: string): void { this.go({ brandId: v ? Number(v) : undefined }); }
  protected setDimension(d: 'category' | 'brand'): void { this.go({ dimension: d }); }
  protected goPage(page: number): void { this.go({ page: Math.min(Math.max(1, page), this.totalPages()) }); }
  /** Header click: ascending first, then descending (whitelisted server sorts only). */
  protected sortCover(col: 'daysOfCover' | 'soldQuantity' | 'sku'): void {
    const cur = this.state().coverSort;
    this.go({ coverSort: (cur === col ? `-${col}` : col) as ShelfCoverSort });
  }
  protected ariaSort(col: 'daysOfCover' | 'soldQuantity' | 'sku'): 'ascending' | 'descending' | null {
    const cur = this.state().coverSort;
    return cur === col ? 'ascending' : cur === `-${col}` ? 'descending' : null;
  }

  // ---- CSV (current view and page only, D6) ---------------------------------------------------

  protected readonly csv = computed(() => this.buildCsv());
  protected exportCsv(): void {
    const c = this.csv();
    if (!c) return;
    downloadCsv(c.name, c.content);
    this.announce.set(`CSV indirildi (${c.rows} satır)`);
  }
  private buildCsv(): { name: string; content: string; rows: number } | null {
    const s = this.state();
    let body: CsvCell[][] = [];
    let head: string[] = [];
    if (s.view === 'ozet' && this.summary()) {
      head = ['Dönem başı', 'Ciro', 'Satış', 'Kalem', 'İptal adedi', 'İptal tutarı'];
      body = this.summary()!.buckets.map((b) => [b.bucketStart, num(b.completedTotal), num(b.completedCount), num(b.completedLineCount), num(b.cancelledCount), num(b.cancelledTotal)]);
    } else if (s.view === 'urunler' && this.top()) {
      head = ['Sıra', 'Ürün', 'SKU', 'Varyant No', 'Adet', 'Birim', 'Ciro', 'Satış sayısı'];
      body = this.top()!.items.map((i, n) => [num(n + 1), i.productFamilyName, i.sku, num(i.variantId), num(i.quantity), i.unit.name, num(i.revenue), num(i.saleCount)]);
    } else if (s.view === 'grup' && this.group()) {
      head = [this.group()!.dimension === 'category' ? 'Kategori' : 'Marka', 'Ciro', 'Satış', 'Kalem'];
      body = this.group()!.items.map((i) => [i.name ?? 'Markasız ürünler', num(i.revenue), num(i.saleCount), num(i.lineCount)]);
    } else if (s.view === 'raf' && this.cover()) {
      head = ['Ürün', 'SKU', 'Varyant No', 'Raf stoğu', 'Birim', 'Minimum', 'Satılan', 'Günlük ortalama', 'Yeterlilik (gün)'];
      body = this.cover()!.items.map((i) => [i.productFamilyName, i.sku, num(i.variantId), num(i.shelfOnHand), i.unit.name,
        i.shelfMinimum === null ? null : num(i.shelfMinimum), num(i.soldQuantity), i.averagePerDay === null ? null : num(i.averagePerDay),
        i.daysOfCover === null ? null : num(Math.round(i.daysOfCover * 10) / 10)]);
    }
    if (body.length === 0) return null;
    return { name: `rapor-${s.view}-${s.range.from}_${s.range.to}.csv`, content: toCsv([head, ...body]), rows: body.length };
  }
  /** Back to the defaults of the current view. */
  protected reset(): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: toReportParams({ ...parseReportQuery(convertToParamMap({}), this.today), view: this.state().view }, this.today) });
  }

  /** Typing updates drafts; a valid pair is committed after the debounce (D3, no apply button). */
  protected onDate(which: 'from' | 'to', value: string): void {
    (which === 'from' ? this.fromDraft : this.toDraft).set(value);
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.commitDates(), DEBOUNCE_MS);
  }
  protected commitDates(): void {
    clearTimeout(this.timer);
    const from = this.fromDraft(), to = this.toDraft();
    if (!from || !to) { this.dateError.set(null); return; }
    const err = rangeError(from, to);
    this.dateError.set(err);
    if (!err && (from !== this.state().range.from || to !== this.state().range.to)) this.go({ range: { from, to } });
  }

  // ---- Loading --------------------------------------------------------------------------------

  protected async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.failure.set(null);
    if (!this.allowed()) { this.loading.set(false); this.waitingForUser = true; return; }
    this.waitingForUser = false;
    const s = this.state();
    this.loading.set(true);
    const range = apiRange(s.range);
    try {
      if (s.view === 'ozet') {
        const r = await this.api.getSalesSummaryReport({ ...range, granularity: s.granularity ?? autoGranularity(s.range) });
        if (seq !== this.loadSeq) return;
        this.summary.set(r);
        this.active.set(0);
        this.announce.set(`Rapor güncellendi: ${r.totals.completedCount} satış, ciro ${formatTry(r.totals.completedTotal)}`);
      } else if (s.view === 'urunler') {
        void this.loadOptions();
        const r = await this.api.getTopVariantsReport({ ...range, sort: s.sort, limit: s.limit, ...(s.categoryId ? { categoryId: s.categoryId } : {}), ...(s.brandId ? { brandId: s.brandId } : {}) });
        if (seq !== this.loadSeq) return;
        this.top.set(r);
        this.announce.set(`Rapor güncellendi: ${r.items.length} satır`);
      } else if (s.view === 'raf') {
        void this.loadOptions();
        const r = await this.api.getShelfCoverReport({ ...range, page: s.page, pageSize: SHELF_PAGE_SIZE, sort: s.coverSort, ...(s.categoryId ? { categoryId: s.categoryId } : {}) });
        if (seq !== this.loadSeq) return;
        if (r.items.length === 0 && r.totalCount > 0 && s.page > 1) { this.go({ page: Math.ceil(r.totalCount / SHELF_PAGE_SIZE) }); return; }
        this.cover.set(r);
        this.announce.set(`Rapor güncellendi: ${r.items.length} satır`);
      } else {
        const r = await this.api.getSalesByGroupReport({ ...range, dimension: s.dimension });
        if (seq !== this.loadSeq) return;
        this.group.set(r);
        this.announce.set(`Rapor güncellendi: ${r.items.length} satır`);
      }
      this.loading.set(false);
    } catch (error) {
      if (seq !== this.loadSeq) return;
      const f = describeFailure(error);
      const rangeMsg = f.kind === 'validation' ? (f.fieldErrors['from'] ?? f.fieldErrors['to'])?.[0] : undefined;
      if (rangeMsg) this.dateError.set(rangeMsg);
      this.failure.set(f.kind === 'forbidden' ? { ...f, message: 'Raporları görme yetkiniz yok.' } : f);
      this.loading.set(false);
    }
  }

  /** Category/brand selects for R2, once; hidden when loading fails. */
  private async loadOptions(): Promise<void> {
    if (this.optionsLoaded) return;
    this.optionsLoaded = true;
    try {
      const [c, b] = await Promise.all([this.api.listCategories({ pageSize: 100, sort: 'name' }), this.api.listBrands({ pageSize: 100, sort: 'name' })]);
      this.categories.set(c.items.map((x) => ({ id: x.categoryId, name: x.name })));
      this.brands.set(b.items.map((x) => ({ id: x.brandId, name: x.name })));
    } catch { this.categories.set(null); this.brands.set(null); }
  }

  // ---- Chart ----------------------------------------------------------------------------------

  private bucketLabel(start: string, g: string, full = false): string {
    return g === 'month' ? MONTH.format(new Date(`${start}T00:00:00Z`)) : formatDateOnly(start, full);
  }
  private isRunning(start: string, g: string): boolean {
    const next = g === 'day' ? addDays(start, 1) : g === 'week' ? addDays(start, 7) : nextMonth(start);
    return start <= this.today && this.today < next;
  }
  /** Tooltip sits just above the bar, never above the card. */
  protected tipTop(c: Column): number { return Math.max(c.y - 8, 96); }
  protected bucketRange(c: Column): string {
    const g = this.summary()!.granularity;
    const start = c.b.bucketStart;
    const end = g === 'day' ? start : g === 'week' ? addDays(start, 6) : addDays(nextMonth(start), -1);
    return end === start ? formatDateOnly(end) : `${formatDateOnly(start, false)} - ${formatDateOnly(end)}`;
  }
  protected onKey(event: KeyboardEvent, n: number): void {
    if (event.key === 'Escape') { this.tip.set(null); return; }
    const i = this.active();
    const next = event.key === 'ArrowRight' ? Math.min(n - 1, i + 1) : event.key === 'ArrowLeft' ? Math.max(0, i - 1) : event.key === 'Home' ? 0 : event.key === 'End' ? n - 1 : null;
    if (next === null) return;
    event.preventDefault();
    this.active.set(next);
    this.tip.set(next);
    const cols = (event.currentTarget as Element).querySelectorAll<SVGGElement>('g.col');
    queueMicrotask(() => cols[next]?.focus());
  }
  /** Roving radio group: arrows move focus and select. */
  protected onRadioKey(event: KeyboardEvent): void {
    const d = event.key === "ArrowRight" || event.key === "ArrowDown" ? 1 : event.key === "ArrowLeft" || event.key === "ArrowUp" ? -1 : 0;
    if (!d) return;
    event.preventDefault();
    const radios = Array.from((event.currentTarget as HTMLElement).parentElement!.querySelectorAll<HTMLButtonElement>("[role=radio]"));
    const next = radios[(radios.indexOf(event.currentTarget as HTMLButtonElement) + d + radios.length) % radios.length];
    next.focus();
    next.click();
  }
  protected show(i: number): void { this.active.set(i); this.tip.set(i); }
}
