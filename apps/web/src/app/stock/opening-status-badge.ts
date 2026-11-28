import { Component, computed, input } from '@angular/core';

const STATUS: Record<string, { label: string; cls: string; path: string }> = {
  DRAFT: { label: 'Taslak', cls: 'badge-warn', path: 'M5 19h4L19 9l-4-4L5 15zM13 7l4 4' },
  POSTED: { label: 'Kesinleşti', cls: 'badge-ok', path: 'M6 11h12v9H6zM8 11V8a4 4 0 0 1 8 0v3' },
  CANCELLED: { label: 'İptal edildi', cls: 'badge-off', path: 'M6 6l12 12M18 6L6 18' },
};

/** Document status pill: text is always present, the icon only reinforces it. An unknown status shows raw and neutral. */
@Component({
  selector: 'app-opening-status',
  template: `<span [class]="'badge badge-icon ' + view().cls"><svg class="ico" viewBox="0 0 24 24" aria-hidden="true"><path [attr.d]="view().path" /></svg>{{ view().label }}</span>`,
})
export class OpeningStatusBadgeComponent {
  readonly status = input.required<string>();
  protected readonly view = computed(() => STATUS[this.status()] ?? { label: this.status(), cls: 'badge-off', path: 'M12 8v4M12 16v.5' });
}
