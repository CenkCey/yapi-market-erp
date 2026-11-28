import { formatQuantity, isZeroQuantity, locationShare } from './quantity';

describe('formatQuantity', () => {
  it.each([
    ['0.000', '0'],
    ['0', '0'],
    ['84.500', '84,5'],
    ['84.000', '84'],
    ['12.000', '12'],
    ['2.250', '2,25'],
    ['18.250', '18,25'],
    ['0.001', '0,001'],
    ['0.050', '0,05'],
    ['999.000', '999'],
    ['1000.000', '1.000'],
    ['1200.000', '1.200'],
    ['1234567.125', '1.234.567,125'],
    ['999999999.999', '999.999.999,999'],
    ['999999999.000', '999.999.999'],
    ['9007199254740993.000', '9.007.199.254.740.993'], // beyond double precision: string only
    ['00012.500', '12,5'],
    ['12', '12'],
    ['12.5', '12,5'],
    [' 7.000 ', '7'],
    ['-3.500', '-3,5'],
    ['-0.000', '0'],
  ])('%s -> %s', (input, expected) => {
    expect(formatQuantity(input)).toBe(expected);
  });

  it('keeps a non-zero fraction on an integral unit (accepted risk L5, never hide data)', () => {
    expect(formatQuantity('5.500')).toBe('5,5');
  });

  it.each(['', 'abc', '1,5', '1.2345', '1e3', '--1', '.5', '5.'])('returns non-canonical %j unchanged', (input) => {
    expect(formatQuantity(input)).toBe(input);
  });
});

describe('isZeroQuantity', () => {
  it('detects zero without floats and treats garbage as non-zero', () => {
    expect(isZeroQuantity('0.000')).toBe(true);
    expect(isZeroQuantity('0')).toBe(true);
    expect(isZeroQuantity('0.001')).toBe(false);
    expect(isZeroQuantity('x')).toBe(false);
  });
});

describe('locationShare', () => {
  it('rounds the shelf share of the total (40 of 360 = 11 percent)', () => {
    expect(locationShare('40.000', '320.000', '0.000', '360.000')).toEqual({ shelf: 11, warehouse: 89, transit: 0, kind: 'split' });
  });

  it('no shelf stock: kind no-shelf', () => {
    expect(locationShare('0.000', '84.500', '0.000', '84.500')).toEqual({ shelf: 0, warehouse: 100, transit: 0, kind: 'no-shelf' });
  });

  it('zero total: kind none', () => {
    expect(locationShare('0.000', '0.000', '0.000', '0.000').kind).toBe('none');
  });

  it('never shows a non-zero part as 0 or a partial part as 100', () => {
    expect(locationShare('0.001', '999999999.998', '0.000', '999999999.999')).toMatchObject({ shelf: 1, warehouse: 99 });
  });

  it('includes transit as its own share', () => {
    expect(locationShare('10.000', '10.000', '30.000', '50.000')).toEqual({ shelf: 20, warehouse: 20, transit: 60, kind: 'split' });
  });

  it('unparseable total counts as none', () => {
    expect(locationShare('1.000', '1.000', '0.000', 'abc').kind).toBe('none');
  });
});
