/** Elements that can take keyboard focus (before the visibility filter). */
export const FOCUSABLE_SELECTOR = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled]):not([type="hidden"])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])',
].join(',');

/** Default layout probe: an element that is not rendered (display:none ancestor, detached) has no client rects. */
export function hasLayout(element: HTMLElement): boolean {
  return element.getClientRects().length > 0;
}

/**
 * True when the element is really reachable: not hidden/inert (self or ancestor), not visibility:hidden/collapse
 * and it has layout. `layout` is injectable so the filter stays unit-testable in jsdom (which has no layout).
 */
export function isVisiblyFocusable(element: HTMLElement, layout: (el: HTMLElement) => boolean = hasLayout): boolean {
  if (element.closest('[hidden], [inert]')) return false;
  const visibility = element.ownerDocument.defaultView?.getComputedStyle(element).visibility;
  if (visibility === 'hidden' || visibility === 'collapse') return false;
  return layout(element);
}

/** Focusable descendants of `root` in DOM order that are really visible. */
export function visibleFocusable(
  root: HTMLElement,
  layout: (el: HTMLElement) => boolean = hasLayout,
): HTMLElement[] {
  return Array.from(root.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter((el) =>
    isVisiblyFocusable(el, layout),
  );
}

/**
 * Focus trap decision. Returns the element that must receive focus (the caller prevents the default Tab),
 * or null when the browser may move focus naturally inside the container.
 */
export function trapTarget(
  candidates: readonly HTMLElement[],
  active: Element | null,
  shiftKey: boolean,
  container: HTMLElement,
): HTMLElement | null {
  if (candidates.length === 0) return container;
  const first = candidates[0];
  const last = candidates[candidates.length - 1];
  const index = active ? candidates.indexOf(active as HTMLElement) : -1;
  if (index === -1) return shiftKey ? last : first; // focus escaped or sits on the container itself
  if (shiftKey && active === first) return last;
  if (!shiftKey && active === last) return first;
  return null;
}
