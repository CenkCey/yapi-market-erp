/** Hand-drawn thin-line icons on a 24x24 grid; rendered with stroke 1.6 and currentColor. UI-only. */
const ICONS: Record<string, readonly string[]> = {
  grid: ['M4 4h7v7H4z', 'M13 4h7v7h-7z', 'M4 13h7v7H4z', 'M13 13h7v7h-7z'],
  bars: ['M4 20h16', 'M6 20v-8h3v8', 'M11 20V6h3v14', 'M16 20v-11h3v11'],
  box: ['M12 3 4 7v10l8 4 8-4V7z', 'M4 7l8 4 8-4', 'M12 11v10'],
  journal: ['M9 3h6v3H9z', 'M7 4.5H5V21h14V4.5h-2', 'M8 11h8', 'M8 15h5'],
  layers: ['M12 3 3 8l9 5 9-5z', 'M3 13l9 5 9-5'],
  shelf: ['M4 4v16', 'M20 4v16', 'M4 9h16', 'M4 15h16', 'M8 6.5h3', 'M13 12.5h4'],
  truck: ['M3 6h11v10H3z', 'M14 9h4l3 3v4h-7', 'M8.5 17.5a1.5 1.5 0 1 1-3 0 1.5 1.5 0 0 1 3 0z', 'M18.5 17.5a1.5 1.5 0 1 1-3 0 1.5 1.5 0 0 1 3 0z'],
  'truck-shelf': ['M3 20h18M5 20V9h14v11M5 14.5h14M9 9V5.5h6V9M12 17.5v-6M9.5 14l2.5-2.5 2.5 2.5'],
  'box-down': ['M12 3v8M8.5 8l3.5 3.5L15.5 8', 'M4 13h5l1 2h4l1-2h5v7H4z'],
  tally: ['M6 5v14', 'M10 5v14', 'M14 5v14', 'M18 5v14', 'M3.5 15.5l17-8'],
  'inbox-check': ['M4 13l2.5-8h11L20 13v6H4z', 'M4 13h4l1 2h6l1-2h4', 'M9 8.5l2 2 4-4'],
  building: ['M4 21V7l8-4 8 4v14', 'M9 21v-5h6v5', 'M8 10h.01', 'M12 10h.01', 'M16 10h.01'],
  users: ['M9 11a3 3 0 1 0 0-6 3 3 0 0 0 0 6z', 'M3.5 19c0-3 2.5-5 5.500-5s5.500 2 5.500 5', 'M16 11a2.500 2.500 0 1 0 0-5', 'M17.500 14.200c1.800.5 3 2 3 4.800'],
  history: ['M4 12a8 8 0 1 0 2.500-5.800', 'M4 4v4h4', 'M12 8v4l3 2'],
  tag: ['M3 12V4h8l10 10-8 8z', 'M7.5 8.5h.01'],
  arrows: ['M4 8h14', 'M14 4l4 4-4 4', 'M20 16H6', 'M10 12l-4 4 4 4'],
  clipcheck: ['M9 3h6v3H9z', 'M7 4.5H5V21h14V4.5h-2', 'M8.5 13.5l2.5 2.5 4.5-5'],
  plus: ['M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16z', 'M12 8v8', 'M8 12h8'],
  receipt: ['M6 3h12v18l-3-2-3 2-3-2-3 2z', 'M9 8h6', 'M9 12h6'],
  help: ['M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18z', 'M12 8a2.5 2.5 0 0 1 2 4c-.8.8-2 1.200-2 2.500', 'M12 17.500h.01'],
  chart: ['M4 20h16', 'M6 20v-6', 'M11 20V9', 'M16 20v-9', 'M4 6l5 3 4-4 5 3'],
  sliders: ['M4 7h10', 'M18 7h2', 'M4 17h2', 'M10 17h10', 'M14 7a2 2 0 1 0 4 0 2 2 0 1 0-4 0', 'M6 17a2 2 0 1 0 4 0 2 2 0 1 0-4 0'],
};

const FALLBACK: readonly string[] = ['M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16z', 'M12 9v3', 'M12 15h.01'];

/** Path data for a named icon; unknown or missing names get a neutral fallback glyph. */
export function navIconPaths(name: string | undefined): readonly string[] {
  return (name && ICONS[name]) || FALLBACK;
}

/** Up to two upper-case initials for the user avatar. */
export function userInitials(displayName: string | null | undefined): string {
  const parts = (displayName ?? '').trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return '?';
  const letters = parts.length === 1 ? [...parts[0]].slice(0, 2) : [[...parts[0]][0], [...parts[parts.length - 1]][0]];
  return letters.join('').toLocaleUpperCase('tr-TR');
}
