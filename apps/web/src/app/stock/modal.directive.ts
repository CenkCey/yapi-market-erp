import { AfterViewInit, Directive, ElementRef, OnDestroy, inject, input, output } from '@angular/core';
import { trapTarget, visibleFocusable } from '../shell/focus-utils';

/**
 * Modal behaviour for a dialog element: initial focus on `[data-autofocus]` (else the first control), Tab trap,
 * Escape dismisses unless busy, focus returns to the opener on destroy.
 */
@Directive({ selector: '[appModal]', host: { '(keydown)': 'onKeydown($event)', tabindex: '-1' } })
export class ModalDirective implements AfterViewInit, OnDestroy {
  readonly busy = input(false);
  readonly dismissed = output<void>();
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private readonly opener = typeof document === 'undefined' ? null : (document.activeElement as HTMLElement | null);

  ngAfterViewInit(): void {
    (this.host.querySelector<HTMLElement>('[data-autofocus]') ?? visibleFocusable(this.host)[0] ?? this.host).focus();
  }

  ngOnDestroy(): void {
    if (this.opener?.isConnected) this.opener.focus();
  }

  protected onKeydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') {
      event.preventDefault();
      if (!this.busy()) this.dismissed.emit();
      return;
    }
    if (event.key === 'Tab') {
      const target = trapTarget(visibleFocusable(this.host), document.activeElement, event.shiftKey, this.host);
      if (target) {
        event.preventDefault();
        target.focus();
      }
    }
  }
}
