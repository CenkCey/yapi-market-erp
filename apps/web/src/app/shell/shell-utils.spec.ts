import { isVisiblyFocusable, trapTarget, visibleFocusable } from './focus-utils';
import { navIconPaths, userInitials } from './nav-icons';

function dom(html: string): HTMLElement {
  const root = document.createElement('div');
  root.innerHTML = html;
  document.body.appendChild(root);
  return root;
}

const laidOut = () => true;

describe('focus-utils', () => {
  afterEach(() => (document.body.innerHTML = ''));

  it('excludes hidden, inert, visibility:hidden and layout-less candidates', () => {
    const root = dom(`
      <a id="ok" href="#">ok</a>
      <button id="hid" hidden>x</button>
      <div inert><button id="inert">x</button></div>
      <button id="vis" style="visibility:hidden">x</button>
      <button id="dis" disabled>x</button>
      <button id="nolayout">x</button>`);
    const layout = (el: HTMLElement) => el.id !== 'nolayout';
    expect(visibleFocusable(root, layout).map((e) => e.id)).toEqual(['ok']);
  });

  it('does not report the hidden collapse toggle as a candidate', () => {
    const root = dom(`<a id="a" href="#">a</a><div style="display:none"><button id="collapse">c</button></div>`);
    const layout = (el: HTMLElement) => !el.closest('[style*="display:none"]');
    expect(visibleFocusable(root, layout).map((e) => e.id)).toEqual(['a']);
  });

  it('isVisiblyFocusable is false without layout (default probe in jsdom has no rects)', () => {
    const root = dom('<button id="b">b</button>');
    expect(isVisiblyFocusable(root.querySelector('button')!)).toBe(false);
    expect(isVisiblyFocusable(root.querySelector('button')!, laidOut)).toBe(true);
  });

  it('trapTarget wraps forward and backward and lets inner moves through', () => {
    const root = dom('<a id="a" href="#">a</a><a id="b" href="#">b</a><a id="c" href="#">c</a>');
    const [a, b, c] = Array.from(root.querySelectorAll<HTMLElement>('a'));
    expect(trapTarget([a, b, c], c, false, root)).toBe(a);
    expect(trapTarget([a, b, c], a, true, root)).toBe(c);
    expect(trapTarget([a, b, c], b, false, root)).toBeNull();
    expect(trapTarget([a, b, c], b, true, root)).toBeNull();
  });

  it('trapTarget pulls escaped focus back and falls back to the container when empty', () => {
    const root = dom('<a id="a" href="#">a</a><a id="b" href="#">b</a>');
    const [a, b] = Array.from(root.querySelectorAll<HTMLElement>('a'));
    const outside = document.createElement('button');
    expect(trapTarget([a, b], outside, false, root)).toBe(a);
    expect(trapTarget([a, b], outside, true, root)).toBe(b);
    expect(trapTarget([a, b], null, false, root)).toBe(a);
    expect(trapTarget([], outside, false, root)).toBe(root);
  });
});

describe('nav-icons', () => {
  it('returns known icon paths and a fallback for unknown or missing names', () => {
    expect(navIconPaths('box').length).toBeGreaterThan(0);
    expect(navIconPaths('nope')).toEqual(navIconPaths(undefined));
    expect(navIconPaths('nope')).not.toEqual(navIconPaths('box'));
  });

  it('derives up to two initials', () => {
    expect(userInitials('Ayşe Yılmaz')).toBe('AY');
    expect(userInitials('ayse')).toBe('AY');
    expect(userInitials('  ')).toBe('?');
    expect(userInitials(undefined)).toBe('?');
    expect(userInitials('Ali Veli Can')).toBe('AC');
  });
});
