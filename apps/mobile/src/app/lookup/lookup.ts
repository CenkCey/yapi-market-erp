import { Component, ElementRef, computed, afterNextRender, inject, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { IonContent } from '@ionic/angular';
import { parseVariantId } from '@yapi/shared-client';
import { RecentVariantsService } from '../core/recent-variants';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';
import { KeypadComponent } from '../shared/keypad';
import { ThemePickerComponent } from '../shared/theme-picker';

export const VARIANT_ID_ERROR = 'Geçerli bir VariantId girin (yalnızca rakam, 1 - 2147483647).';

/** M03: numeric VariantId entry through the in-app keypad (ADR-053; hardware keys and Enter still work). Validates locally, then opens the detail screen (which loads the variant). */
@Component({
  selector: 'app-lookup',
  imports: [FormsModule, RouterLink, IonContent, IconComponent, KeypadComponent, ThemePickerComponent],
  templateUrl: './lookup.html',
  host: { class: 'pg kpg' },
})
export class LookupComponent {
  private readonly router = inject(Router);
  protected readonly session = inject(SessionService);
  protected readonly recent = inject(RecentVariantsService);
  private readonly input = viewChild<ElementRef<HTMLInputElement>>('variantInput');

  protected readonly text = signal('');
  protected readonly inputError = signal<string | null>(null);
  protected readonly menuOpen = signal(false);
  protected readonly canSupport = computed(() => !!this.session.currentUser()?.permissions.includes('Support.Submit'));
  protected readonly hasHome = computed(() => !!this.session.currentUser()?.permissions.includes('Stock.Read'));

  constructor() {
    afterNextRender(() => this.input()?.nativeElement.focus());
  }

  protected async search(): Promise<void> {
    const variantId = parseVariantId(this.text());
    if (variantId === null) {
      this.inputError.set(VARIANT_ID_ERROR);
      this.input()?.nativeElement.focus();
      return;
    }
    this.inputError.set(null);
    await this.open(variantId);
  }

  protected open(variantId: number): Promise<boolean> {
    return this.router.navigate(['/urun', variantId]);
  }

  protected clearError(): void {
    this.inputError.set(null);
  }

  protected logout(): Promise<void> {
    return this.session.logout();
  }
}
