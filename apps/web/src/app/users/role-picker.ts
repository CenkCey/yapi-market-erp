import { Component, computed, input, model } from '@angular/core';
import { ROLE_DESCRIPTIONS, ROLE_LABELS, ROLE_ORDER, sortRoles } from '../core/roles';

/** Role checkboxes in ADR-026 order. Unknown roles from the API stay in the set unchanged and are shown read-only (never silently dropped). */
@Component({ selector: 'app-role-picker', templateUrl: './role-picker.html' })
export class RolePickerComponent {
  readonly roles = model<string[]>([]);
  readonly prefix = input('rp');
  /** Rows that are checked and disabled, each with its explanation (e.g. own Yönetici). */
  readonly locked = input<Record<string, string>>({});
  readonly error = input<string | null>(null);
  readonly disabled = input(false);
  readonly hideLegend = input(false);

  protected readonly rows = ROLE_ORDER.map((role) => ({ role, label: ROLE_LABELS[role], description: ROLE_DESCRIPTIONS[role] }));
  protected readonly unknown = computed(() => this.roles().filter((r) => !(ROLE_ORDER as readonly string[]).includes(r)));

  protected toggle(role: string, checked: boolean): void {
    const next = checked ? [...this.roles().filter((r) => r !== role), role] : this.roles().filter((r) => r !== role);
    this.roles.set(sortRoles(next));
  }
}
