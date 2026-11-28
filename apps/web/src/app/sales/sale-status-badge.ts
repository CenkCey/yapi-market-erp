import { Component, computed, input } from '@angular/core';

const STATUS: Record<string, { label: string; cls: string }> = {
  COMPLETED: { label: 'Tamamlandı', cls: 'badge-ok' },
  CANCELLED: { label: 'İptal', cls: 'badge-err' },
};

/** Status pill; text always present. Unknown status shows raw and neutral. */
@Component({
  selector: 'app-sale-status',
  template: `<span [class]="'badge ' + view().cls">{{ view().label }}</span>`,
})
export class SaleStatusBadgeComponent {
  readonly status = input.required<string>();
  protected readonly view = computed(() => STATUS[this.status()] ?? { label: this.status(), cls: 'badge-off' });
}
