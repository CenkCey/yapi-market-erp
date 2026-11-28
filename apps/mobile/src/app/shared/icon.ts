import { Component, input } from '@angular/core';

const circle = (cx: number, cy: number, r: number) => `M${cx - r} ${cy}a${r} ${r} 0 1 0 ${2 * r} 0a${r} ${r} 0 1 0 ${-2 * r} 0`;

/** Inline 24px stroke icons from internal design notes (no icon library, ADR-053). */
export const ICONS = {
  home: 'M3 10.5 12 3l9 7.5V20a1 1 0 0 1-1 1h-5v-6H9v6H4a1 1 0 0 1-1-1z',
  hash: 'M5 9h14M5 15h14M10 3 8 21M16 3l-2 18',
  list: 'M9 6h11M9 12h11M9 18h11M4.5 6h.01M4.5 12h.01M4.5 18h.01',
  truck: 'M2.5 6.5h11v9h-11zM13.5 9.5h4l3 3v3h-7' + circle(6.5, 17.5, 1.8) + circle(16.5, 17.5, 1.8),
  clip: 'M7 4.5h10a2 2 0 0 1 2 2V19a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6.5a2 2 0 0 1 2-2zM9 3h6v3H9zM9 13l2 2 4-4',
  refresh: 'M20 11a8 8 0 1 0-2.3 5.7M20 4v7h-7',
  back: 'M15 5l-7 7 7 7',
  chev: 'M9 5l7 7-7 7',
  check: 'M5 12.5l4.5 4.5L19 7.5',
  x: 'M6 6l12 12M18 6 6 18',
  warn: 'M12 3.5 2.5 20h19zM12 10v4.5M12 17.2h.01',
  lock: 'M7 11h10a2 2 0 0 1 2 2v6a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2v-6a2 2 0 0 1 2-2zM8 11V8a4 4 0 0 1 8 0v3',
  clock: circle(12, 12, 9) + 'M12 7v5l3 2',
  shelf: 'M4 3.5v17M20 3.5v17M4 9h16M4 15h16M7 6.5h4M13 12.5h4M7 18h3',
  wh: 'M3 10 12 4l9 6v10.5H3zM7 20.5v-6h10v6M7 17.5h10',
  bksp: 'M9 5h11v14H9l-6-7zM12 9.5l5 5M17 9.5l-5 5',
  info: circle(12, 12, 9) + 'M12 11v6M12 7.5h.01',
  arrow: 'M5 12h14M13 6l6 6-6 6',
  pencil: 'M4 20h4L19 9l-4-4L4 16zM14 6l4 4',
  pause: circle(12, 12, 9) + 'M10 9v6M14 9v6',
  diff: 'M7 4v6M4 7h6M14 17h6M5 20 19 4',
  eye: 'M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12z' + circle(12, 12, 3),
} as const;
export type IconName = keyof typeof ICONS;

/** `<svg icon="truck"></svg>`: decorative, the text next to it carries the meaning. */
@Component({
  selector: 'svg[icon]',
  template: '<svg:path [attr.d]="paths[icon()]" />',
  host: { class: 'i', viewBox: '0 0 24 24', width: '24', height: '24', /* intrinsic size: WebKit otherwise sizes a bare svg as 300x150 in grid tracks */ 'aria-hidden': 'true', focusable: 'false' },
})
export class IconComponent {
  readonly icon = input.required<IconName>();
  protected readonly paths = ICONS;
}
