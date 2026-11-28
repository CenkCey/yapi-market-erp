import { OpeningBalanceLine, OpeningBalanceLineInput, UnitSummary } from '@yapi/shared-client';
import { formatQuantity, millisToCanonical, toMillis } from '../core/quantity';
import { QuantityParse, canonicalToInput, parseQuantityInput } from './opening-quantity';

/** Pure draft model of the count sheet: one row per variant, a text cell per location. Quantities stay strings. */
export type OpeningLoc = 'SHELF_AREA' | 'WAREHOUSE';
export const OPENING_LOCS: readonly OpeningLoc[] = ['SHELF_AREA', 'WAREHOUSE'];
export const LOC_LABEL: Record<OpeningLoc, string> = { SHELF_AREA: 'Raf alanı', WAREHOUSE: 'Depo' };
export const MAX_LINES = 1000;

export interface DraftRow {
  variantId: number;
  sku: string;
  name: string;
  unit: UnitSummary;
  isActive: boolean;
  /** Raw input text, e.g. "35,5"; empty means "this location is not opened". */
  shelf: string;
  warehouse: string;
}

export const cellKey = (variantId: number, loc: OpeningLoc): string => `${variantId}:${loc}`;
export const cellText = (row: DraftRow, loc: OpeningLoc): string => (loc === 'SHELF_AREA' ? row.shelf : row.warehouse);
export const parseCell = (row: DraftRow, loc: OpeningLoc): QuantityParse => parseQuantityInput(cellText(row, loc), row.unit);

/** Groups server lines by variantId in order of first appearance (line ids are not stable; variant x location is the key). */
export function rowsFromLines(lines: readonly OpeningBalanceLine[]): DraftRow[] {
  const rows = new Map<number, DraftRow>();
  for (const line of lines) {
    let row = rows.get(line.variantId);
    if (!row) {
      row = { variantId: line.variantId, sku: line.sku, name: line.productFamilyName, unit: line.unit, isActive: line.isActive, shelf: '', warehouse: '' };
      rows.set(line.variantId, row);
    }
    if (line.location === 'SHELF_AREA') row.shelf = canonicalToInput(line.quantity);
    else if (line.location === 'WAREHOUSE') row.warehouse = canonicalToInput(line.quantity);
  }
  return [...rows.values()];
}

export function setCell(rows: readonly DraftRow[], variantId: number, loc: OpeningLoc, text: string): DraftRow[] {
  return rows.map((r) => (r.variantId !== variantId ? r : loc === 'SHELF_AREA' ? { ...r, shelf: text } : { ...r, warehouse: text }));
}

export function removeRow(rows: readonly DraftRow[], variantId: number): DraftRow[] {
  return rows.filter((r) => r.variantId !== variantId);
}

/** Appends a row; a variant already in the sheet is never added twice (each variant x location at most once). */
export function addRow(rows: readonly DraftRow[], row: DraftRow): { rows: DraftRow[]; duplicate: boolean } {
  return rows.some((r) => r.variantId === row.variantId) ? { rows: [...rows], duplicate: true } : { rows: [...rows, row], duplicate: false };
}

export interface LineSlot {
  variantId: number;
  location: OpeningLoc;
}

/** Valid non-empty cells in row order, shelf before depot; `slots[i]` maps `lines[i]` back to its cell for server errors. */
export function toLineInputs(rows: readonly DraftRow[]): { lines: OpeningBalanceLineInput[]; slots: LineSlot[] } {
  const lines: OpeningBalanceLineInput[] = [];
  const slots: LineSlot[] = [];
  for (const row of rows) {
    for (const location of OPENING_LOCS) {
      const parsed = parseCell(row, location);
      if (parsed.kind === 'ok') {
        lines.push({ variantId: row.variantId, location, quantity: parsed.canonical });
        slots.push({ variantId: row.variantId, location });
      }
    }
  }
  return { lines, slots };
}

export interface DraftErrors {
  /** Cell messages keyed by cellKey. */
  cells: Map<string, string>;
  /** Row-level messages keyed by variantId. */
  rows: Map<number, string>;
}

/** Client prechecks only (UX): the backend validates again. */
export function localErrors(rows: readonly DraftRow[]): DraftErrors {
  const cells = new Map<string, string>();
  const rowMsgs = new Map<number, string>();
  for (const row of rows) {
    let any = false;
    for (const loc of OPENING_LOCS) {
      const parsed = parseCell(row, loc);
      if (parsed.kind === 'error') cells.set(cellKey(row.variantId, loc), parsed.message);
      if (parsed.kind !== 'empty') any = true;
    }
    if (!any) rowMsgs.set(row.variantId, 'Raf alanı veya depo için bir miktar girin. Açılmayacaksa satırı kaldırın.');
  }
  return { cells, rows: rowMsgs };
}

export const SERVER_QUANTITY_MESSAGE = 'Sunucu bu miktarı kabul etmedi (pozitif, birime uygun, en çok 3 ondalık).';
export const SERVER_VARIANT_MESSAGE = 'Varyant bulunamadı.';
export const SERVER_LINES_MESSAGE = 'Satır listesi kabul edilmedi: bir belgede 1 ile 1000 arası satır olmalı.';

export interface MappedServerErrors extends DraftErrors {
  /** Messages with no row (key `lines`). */
  general: string[];
  /** True when a key could not be mapped to a cell, row or the list. */
  unmapped: boolean;
}

/** Maps 400 `errors` keys `lines[i].quantity|variantId|location` and `lines` back to the sheet via the slot index. */
export function mapServerErrors(fieldErrors: Record<string, string[]>, slots: readonly LineSlot[]): MappedServerErrors {
  const result: MappedServerErrors = { cells: new Map(), rows: new Map(), general: [], unmapped: false };
  for (const key of Object.keys(fieldErrors)) {
    if (key === 'lines') {
      result.general.push(SERVER_LINES_MESSAGE);
      continue;
    }
    const match = /^lines\[(\d+)\]\.(quantity|variantId|location)$/.exec(key);
    const slot = match ? slots[Number(match[1])] : undefined;
    if (!match || !slot) {
      result.unmapped = true;
      continue;
    }
    if (match[2] === 'variantId') result.rows.set(slot.variantId, SERVER_VARIANT_MESSAGE);
    else result.cells.set(cellKey(slot.variantId, slot.location), match[2] === 'quantity' ? SERVER_QUANTITY_MESSAGE : 'Konum geçersiz.');
  }
  return result;
}

/** Saved-state snapshot (trimmed cell text by cellKey) used to count unsaved changes. */
export function snapshotOf(rows: readonly DraftRow[]): Map<string, string> {
  const map = new Map<string, string>();
  for (const row of rows) {
    for (const loc of OPENING_LOCS) {
      const text = cellText(row, loc).trim();
      if (text !== '') map.set(cellKey(row.variantId, loc), text);
    }
  }
  return map;
}

/** Number of cells whose text differs from the snapshot (added, removed or edited). */
export function countChanges(baseline: ReadonlyMap<string, string>, rows: readonly DraftRow[]): number {
  const current = snapshotOf(rows);
  let changes = 0;
  for (const [key, text] of current) if (baseline.get(key) !== text) changes++;
  for (const key of baseline.keys()) if (!current.has(key)) changes++;
  return changes;
}

export interface UnitTotal {
  unit: string;
  /** Display text, e.g. "268,5". Never summed across units. */
  total: string;
}

export interface DraftSummary {
  variants: number;
  lines: number;
  shelfLines: number;
  warehouseLines: number;
  unitTotals: UnitTotal[];
  inactive: DraftRow[];
}

/** Counts and per-unit exact totals (BigInt thousandths) over the valid cells. */
export function summarizeRows(rows: readonly DraftRow[]): DraftSummary {
  let shelfLines = 0;
  let warehouseLines = 0;
  const totals = new Map<number, { unit: string; millis: bigint }>();
  for (const row of rows) {
    for (const loc of OPENING_LOCS) {
      const parsed = parseCell(row, loc);
      if (parsed.kind !== 'ok') continue;
      if (loc === 'SHELF_AREA') shelfLines++;
      else warehouseLines++;
      const entry = totals.get(row.unit.unitId) ?? { unit: row.unit.name, millis: 0n };
      entry.millis += toMillis(parsed.canonical) ?? 0n;
      totals.set(row.unit.unitId, entry);
    }
  }
  return {
    variants: rows.length,
    lines: shelfLines + warehouseLines,
    shelfLines,
    warehouseLines,
    unitTotals: [...totals.values()].map((t) => ({ unit: t.unit, total: formatQuantity(millisToCanonical(t.millis)) })),
    inactive: rows.filter((r) => !r.isActive),
  };
}

/** Clipboard TSV of the sheet: VariantNo, Raf, Depo (raw text) so nothing is lost on a stale save. */
export function toTsv(rows: readonly DraftRow[]): string {
  return rows.map((r) => `${r.variantId}\t${r.shelf.trim()}\t${r.warehouse.trim()}`).join('\n');
}
