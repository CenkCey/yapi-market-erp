/** A number cell: exported as a plain number with decimal comma and never escaped. */
export interface NumCell { n: string }
export type CsvCell = string | NumCell | null;
export const num = (n: string | number): NumCell => ({ n: String(n) });

/** "8.000" -> "8", "1250.50" -> "1250,5": no thousand dots so Excel-tr parses it. */
function plain(n: string): string {
  const t = /^-?\d+\.\d+$/.test(n) ? n.replace(/0+$/, '').replace(/\.$/, '') : n;
  return t.replace('.', ',');
}

/** Spreadsheet formula injection: text starting with = + - @ TAB CR gets a leading apostrophe. */
export const escapeText = (s: string): string => `"${(/^[\t\r]|^\s*[=+\-@]/.test(s) ? `'${s}` : s).replace(/"/g, '""')}"`;

const cell = (c: CsvCell): string => (c === null ? '' : typeof c === 'string' ? escapeText(c) : plain(c.n));

/** UTF-8 BOM, `;` separator, CRLF. */
export function toCsv(rows: readonly (readonly CsvCell[])[]): string {
  return '﻿' + rows.map((r) => r.map(cell).join(';')).join('\r\n') + '\r\n';
}

export function downloadCsv(name: string, content: string): void {
  const url = URL.createObjectURL(new Blob([content], { type: 'text/csv;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  URL.revokeObjectURL(url);
}
