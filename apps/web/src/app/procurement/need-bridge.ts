import { Component, computed, input } from '@angular/core';
import { ProcurementNeed } from '@yapi/shared-client';
import { formatQuantity } from '../core/quantity';
import { STATE_VIEW, bridgeOf, formatSigned, formulaLine } from './procurement-common';

/** "Depo dengesi": presentational; every figure is server-computed, only bar geometry is derived here (W10 6.2). */
@Component({
  selector: 'app-need-bridge',
  template: `
    <figure class="need-bridge" [style.--zero.%]="b().zeroX">
      <dl class="need-dl">
        @for (r of b().rows; track r.key) {
          <div class="need-row" [class.is-result]="r.kind === 'result'" [attr.data-state]="r.kind === 'result' ? b().state : null">
            <dt>{{ r.sign }} {{ r.label }}</dt>
            <dd class="need-track-wrap">
              <span class="need-track" aria-hidden="true">
                <span class="need-zero"></span>
                @if (b().minX !== null) { <span class="need-tick" [style.left.%]="b().minX"></span> }
                @if (b().targetX !== null) { <span class="need-tick need-tick-target" [style.left.%]="b().targetX"></span> }
                <span class="need-bar" [class]="'need-' + r.kind" [style.left.%]="r.x" [style.width.%]="r.w"></span>
                @if (r.kind === 'result' && b().ghost; as g) { <span class="need-ghost" [style.left.%]="g.x" [style.width.%]="g.w"></span> }
              </span>
              <span class="need-val">{{ r.value }} <span class="muted">{{ unit() }}</span>
                @if (r.kind === 'result' && stateView(); as s) { <span class="badge" [class]="s.cls">{{ s.label }}</span> }
              </span>
            </dd>
          </div>
        }
        <div class="need-meta">
          <dt>Minimum</dt><dd>{{ need().warehouseMinimum === null ? 'Minimum tanımlı değil' : fq(need().warehouseMinimum!) + ' ' + unit() }}</dd>
          <dt>Hedef</dt><dd>{{ need().targetStock === null ? 'Hedef stok tanımlı değil' : fq(need().targetStock!) + ' ' + unit() }}</dd>
        </div>
      </dl>
      @if (b().ghost; as g) {
        <p class="need-ghost-note">+ {{ fq(quantity()!) }} sipariş ile {{ g.total }} {{ unit() }}@if (b().overshoot; as o) { · Hedefin {{ o }} üzerinde }</p>
      }
      <figcaption class="muted">{{ formula() }}</figcaption>
    </figure>
  `,
})
export class NeedBridgeComponent {
  readonly need = input.required<ProcurementNeed>();
  readonly suggested = input.required<string>();
  /** Canonical quantity currently in the order form (live), or null. */
  readonly quantity = input<string | null>(null);
  readonly unit = input('');
  protected readonly b = computed(() => bridgeOf(this.need(), this.quantity()));
  protected readonly stateView = computed(() => STATE_VIEW[this.b().state]);
  protected readonly formula = computed(() => formulaLine(this.need(), this.suggested()));
  protected readonly fq = formatQuantity;
  protected readonly fs = formatSigned;
}
