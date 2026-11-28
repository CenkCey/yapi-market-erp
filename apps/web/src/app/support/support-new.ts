import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { ApiClient, CreateSupportRequestRequest, SUPPORT_CATEGORIES, SUPPORT_PRIORITIES, SupportCategory, SupportPriority } from '@yapi/shared-client';
import { CATEGORY_LABELS, PRIORITY_LABELS, supportFailure } from './support-format';
import { lastTraceId } from './support-context';

export const TITLE_MAX = 120;
export const BODY_MAX = 4000;
const DRAFT_KEY = 'support.draft';

export interface Draft { category: SupportCategory | null; priority: SupportPriority; title: string; body: string }
export const EMPTY_DRAFT: Draft = { category: null, priority: 'NORMAL', title: '', body: '' };

/** Local prechecks only (UX); the API's VALIDATION_FAILED stays authoritative. Whitespace-only counts as empty. */
export function validateDraft(d: Draft): { category?: string; title?: string; body?: string } {
  const e: { category?: string; title?: string; body?: string } = {};
  if (!d.category) e.category = 'Bir tür seçin.';
  const t = d.title.trim(), b = d.body.trim();
  if (!t) e.title = 'Başlık gerekli.'; else if (t.length > TITLE_MAX) e.title = 'Başlık en çok 120 karakter olabilir.';
  if (!b) e.body = 'Açıklama gerekli.'; else if (b.length > BODY_MAX) e.body = 'Açıklama en çok 4000 karakter olabilir.';
  return e;
}

/** Route TEMPLATE of the page the user came from, never the concrete URL. */
export const ROUTE_TEMPLATE = '/destek/yeni';

/** `/destek/yeni`: create form. No idempotency key exists, so submit is guarded synchronously and never auto-retried. */
@Component({ selector: 'app-support-new', imports: [RouterLink], templateUrl: './support-new.html' })
export class SupportNewComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);

  protected readonly categories = SUPPORT_CATEGORIES;
  protected readonly priorities = SUPPORT_PRIORITIES;
  protected readonly categoryLabels = CATEGORY_LABELS;
  protected readonly priorityLabels = PRIORITY_LABELS;
  protected readonly titleMax = TITLE_MAX;
  protected readonly bodyMax = BODY_MAX;

  protected readonly draft = signal<Draft>(EMPTY_DRAFT);
  protected readonly errors = signal<{ category?: string; title?: string; body?: string }>({});
  protected readonly submitting = signal(false);
  /** After a network failure with no response: stays true until the user edits something. */
  protected readonly uncertain = signal(false);
  protected readonly rateMinutes = signal<number | null>(null);
  protected readonly message = signal<string | null>(null);
  protected readonly traceId = lastTraceId;
  protected readonly canSubmit = computed(() => !this.submitting() && !this.uncertain());
  private inFlight = false;

  ngOnInit(): void {
    try {
      const raw = sessionStorage.getItem(DRAFT_KEY);
      if (raw) this.draft.set({ ...EMPTY_DRAFT, ...(JSON.parse(raw) as Partial<Draft>) });
    } catch { /* no draft */ }
  }

  protected edit(patch: Partial<Draft>): void {
    this.draft.update((d) => ({ ...d, ...patch }));
    this.uncertain.set(false);
    this.message.set(null);
    this.rateMinutes.set(null);
    try { sessionStorage.setItem(DRAFT_KEY, JSON.stringify(this.draft())); } catch { /* ignore */ }
  }

  protected pickCategory(event: KeyboardEvent, current: SupportCategory | null): void {
    const d = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : event.key === 'ArrowLeft' || event.key === 'ArrowUp' ? -1 : 0;
    if (!d) return;
    event.preventDefault();
    const i = current ? SUPPORT_CATEGORIES.indexOf(current) : -1;
    const next = SUPPORT_CATEGORIES[(i + d + SUPPORT_CATEGORIES.length) % SUPPORT_CATEGORIES.length];
    this.edit({ category: next });
    queueMicrotask(() => (document.getElementById(`sp-cat-${next}`) as HTMLElement | null)?.focus());
  }

  protected async submit(event?: Event): Promise<void> {
    event?.preventDefault();
    if (this.inFlight || this.uncertain()) return; // synchronous guard: a second submit event is ignored
    const d = this.draft();
    const errors = validateDraft(d);
    this.errors.set(errors);
    if (errors.category || errors.title || errors.body) {
      queueMicrotask(() => (document.querySelector('[aria-invalid="true"], .sp-tiles [aria-checked]') as HTMLElement | null)?.focus());
      return;
    }
    this.inFlight = true;
    this.submitting.set(true);
    this.message.set(null);
    this.rateMinutes.set(null);
    const trace = lastTraceId();
    const request: CreateSupportRequestRequest = {
      category: d.category as SupportCategory, priority: d.priority, title: d.title.trim(), body: d.body.trim(), clientChannel: 'web', route: ROUTE_TEMPLATE,
      ...(trace ? { lastTraceId: trace } : {}),
    };
    try {
      const created = await this.api.createSupportRequest(request);
      try { sessionStorage.removeItem(DRAFT_KEY); } catch { /* ignore */ }
      // The flag stays set: the page is left for the new request.
      await this.router.navigate(['/destek', created.value.supportRequestId], { state: { created: true } });
    } catch (e) {
      const f = supportFailure(e);
      this.inFlight = false;
      this.submitting.set(false);
      if (f.kind === 'network') { this.uncertain.set(true); return; }
      if (f.kind === 'rate') { this.rateMinutes.set(f.minutes ?? 1); return; }
      if (f.kind === 'validation') {
        this.errors.set({ category: f.fieldErrors['category']?.[0], title: f.fieldErrors['title']?.[0], body: f.fieldErrors['body']?.[0] });
        if (!Object.values(this.errors()).some(Boolean)) this.message.set('Girilen bilgiler geçersiz. Lütfen alanları kontrol edin.');
        return;
      }
      this.message.set(f.kind === 'forbidden' ? 'Bu işlem için yetkiniz yok.' : 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.');
    }
  }
}
