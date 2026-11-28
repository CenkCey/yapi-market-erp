import { OpeningBalanceLine, UnitSummary } from '@yapi/shared-client';
import {
  DraftRow,
  addRow,
  cellKey,
  countChanges,
  localErrors,
  mapServerErrors,
  removeRow,
  rowsFromLines,
  setCell,
  snapshotOf,
  summarizeRows,
  toLineInputs,
  toTsv,
} from './opening-draft';

const CUVAL: UnitSummary = { unitId: 1, code: 'CUV', name: 'Çuval', allowsFractionalQuantity: false };
const METRE: UnitSummary = { unitId: 2, code: 'M', name: 'Metre', allowsFractionalQuantity: true };
const row = (variantId: number, shelf = '', warehouse = '', unit = CUVAL, isActive = true): DraftRow => ({
  variantId, sku: 'SKU-' + variantId, name: 'Ürün ' + variantId, unit, isActive, shelf, warehouse,
});
const line = (variantId: number, location: string, quantity: string, unit = CUVAL, isActive = true): OpeningBalanceLine => ({
  lineId: variantId * 10, variantId, sku: 'SKU-' + variantId, productFamilyName: 'Ürün ' + variantId, unit, isActive, location, quantity,
});

describe('rowsFromLines', () => {
  it('groups by variant in order of first appearance and shows trimmed input text', () => {
    const rows = rowsFromLines([
      line(7, 'SHELF_AREA', '20.000'),
      line(3, 'WAREHOUSE', '35.500', METRE),
      line(7, 'WAREHOUSE', '140.000'),
      line(3, 'SHELF_AREA', '0.250', METRE),
    ]);
    expect(rows.map((r) => [r.variantId, r.shelf, r.warehouse])).toEqual([
      [7, '20', '140'],
      [3, '0,25', '35,5'],
    ]);
    expect(rows[1].unit).toEqual(METRE);
  });

  it('carries the inactive flag and ignores unknown location codes', () => {
    const rows = rowsFromLines([line(1, 'SHELF_AREA', '5.000', CUVAL, false), line(1, 'MARS', '9.000')]);
    expect(rows).toHaveLength(1);
    expect(rows[0].isActive).toBe(false);
    expect(rows[0].warehouse).toBe('');
  });
});

describe('row operations', () => {
  it('addRow refuses a variant that is already in the sheet (each variant x location once)', () => {
    const first = addRow([], row(1, '5'));
    expect(first.duplicate).toBe(false);
    const again = addRow(first.rows, row(1, '9'));
    expect(again.duplicate).toBe(true);
    expect(again.rows).toHaveLength(1);
    expect(again.rows[0].shelf).toBe('5');
  });

  it('setCell and removeRow are immutable', () => {
    const rows = [row(1, '5'), row(2, '6')];
    const edited = setCell(rows, 2, 'WAREHOUSE', '7');
    expect(rows[1].warehouse).toBe('');
    expect(edited[1].warehouse).toBe('7');
    expect(removeRow(edited, 1).map((r) => r.variantId)).toEqual([2]);
    expect(edited).toHaveLength(2);
  });
});

describe('toLineInputs', () => {
  it('emits non-empty valid cells in row order, shelf before depot, canonical 3-decimal strings', () => {
    const { lines, slots } = toLineInputs([row(5, '', '3'), row(9, '12', '4', METRE), row(2, '1,5', '', METRE)]);
    expect(lines).toEqual([
      { variantId: 5, location: 'WAREHOUSE', quantity: '3.000' },
      { variantId: 9, location: 'SHELF_AREA', quantity: '12.000' },
      { variantId: 9, location: 'WAREHOUSE', quantity: '4.000' },
      { variantId: 2, location: 'SHELF_AREA', quantity: '1.500' },
    ]);
    expect(slots).toEqual([
      { variantId: 5, location: 'WAREHOUSE' },
      { variantId: 9, location: 'SHELF_AREA' },
      { variantId: 9, location: 'WAREHOUSE' },
      { variantId: 2, location: 'SHELF_AREA' },
    ]);
  });

  it('skips invalid cells (they are reported by localErrors, never sent)', () => {
    expect(toLineInputs([row(1, '12,5', '4')]).lines).toEqual([{ variantId: 1, location: 'WAREHOUSE', quantity: '4.000' }]);
  });
});

describe('localErrors', () => {
  it('reports per cell with the unit-aware message and a row error when nothing is entered', () => {
    const errors = localErrors([row(1, '12,5', '4'), row(2, '0', ''), row(3), row(4, '1.200', '5', METRE)]);
    expect(errors.cells.get(cellKey(1, 'SHELF_AREA'))).toBe('Çuval kesirli olamaz. Tam sayı girin.');
    expect(errors.cells.has(cellKey(1, 'WAREHOUSE'))).toBe(false);
    expect(errors.cells.get(cellKey(2, 'SHELF_AREA'))).toContain('boş bırakın');
    expect(errors.cells.get(cellKey(4, 'SHELF_AREA'))).toContain('Nokta binlik ayırıcı');
    expect([...errors.rows.keys()]).toEqual([3]);
  });

  it('a row with only an invalid cell is not an "empty row"', () => {
    expect(localErrors([row(2, '0', '')]).rows.size).toBe(0);
  });
});

describe('mapServerErrors', () => {
  const slots = [
    { variantId: 5, location: 'WAREHOUSE' as const },
    { variantId: 9, location: 'SHELF_AREA' as const },
    { variantId: 9, location: 'WAREHOUSE' as const },
  ];

  it('maps lines[i].quantity back to the cell and lines[i].variantId to the row', () => {
    const mapped = mapServerErrors({ 'lines[0].quantity': ['x'], 'lines[2].quantity': ['y'], 'lines[1].variantId': ['z'] }, slots);
    expect([...mapped.cells.keys()]).toEqual([cellKey(5, 'WAREHOUSE'), cellKey(9, 'WAREHOUSE')]);
    expect(mapped.cells.get(cellKey(5, 'WAREHOUSE'))).toBe('Sunucu bu miktarı kabul etmedi (pozitif, birime uygun, en çok 3 ondalık).');
    expect(mapped.rows.get(9)).toBe('Varyant bulunamadı.');
    expect(mapped.unmapped).toBe(false);
  });

  it('does not show the server message text, and maps lines to a list-level message', () => {
    const mapped = mapServerErrors({ lines: ['server text'], 'lines[1].location': ['server text'] }, slots);
    expect(mapped.general).toHaveLength(1);
    expect(mapped.general[0]).not.toContain('server text');
    expect(mapped.cells.get(cellKey(9, 'SHELF_AREA'))).toBe('Konum geçersiz.');
  });

  it('flags keys it cannot place (out-of-range index, header names)', () => {
    expect(mapServerErrors({ 'lines[7].quantity': ['x'] }, slots).unmapped).toBe(true);
    expect(mapServerErrors({ 'If-Match': ['x'] }, slots).unmapped).toBe(true);
    expect(mapServerErrors({ 'lines[01].quantity': ['x'] }, slots).cells.size).toBe(1); // index parsed numerically
  });
});

describe('countChanges', () => {
  it('counts edited, added and removed cells against the snapshot', () => {
    const base = snapshotOf([row(1, '5', '6'), row(2, '7', '')]);
    expect(countChanges(base, [row(1, '5', '6'), row(2, '7', '')])).toBe(0);
    expect(countChanges(base, [row(1, '5', '9'), row(2, '7', '')])).toBe(1);
    expect(countChanges(base, [row(1, '5', '6')])).toBe(1); // removed row with one cell
    expect(countChanges(base, [row(1, '5', '6'), row(2, '7', '3'), row(3, '1', '')])).toBe(2);
    expect(countChanges(base, [row(1, ' 5 ', '6'), row(2, '7', '')])).toBe(0); // whitespace is not a change
  });
});

describe('summarizeRows', () => {
  it('counts variants, lines per location and inactive rows', () => {
    const s = summarizeRows([row(1, '5', '6'), row(2, '', '7', METRE, false), row(3)]);
    expect(s).toMatchObject({ variants: 3, lines: 3, shelfLines: 1, warehouseLines: 2 });
    expect(s.inactive.map((r) => r.variantId)).toEqual([2]);
  });

  it('totals per unit with exact decimals (no float drift) and never sums across units', () => {
    const s = summarizeRows([
      row(1, '0,1', '0,2', METRE), // 0.1 + 0.2 must be exactly 0,3
      row(2, '268,5', '', METRE),
      row(3, '4680', '', CUVAL),
      row(4, '1000', '2,5', CUVAL), // invalid for an integral unit: excluded
    ]);
    expect(s.unitTotals).toEqual([
      { unit: 'Metre', total: '268,8' },
      { unit: 'Çuval', total: '5.680' },
    ]);
  });

  it('is exact at the maximum', () => {
    const s = summarizeRows([row(1, '999999999,999', '999999999,999', METRE)]);
    expect(s.unitTotals[0].total).toBe('1.999.999.999,998');
  });

  it('ignores invalid cells in totals and line counts', () => {
    const s = summarizeRows([row(1, 'abc', '0', METRE)]);
    expect(s.lines).toBe(0);
    expect(s.unitTotals).toEqual([]);
  });
});

describe('toTsv', () => {
  it('writes VariantNo, Raf, Depo with the raw text', () => {
    expect(toTsv([row(1, '5', ' 6,5 '), row(2, '', '7')])).toBe('1\t5\t6,5\n2\t\t7');
  });
});
