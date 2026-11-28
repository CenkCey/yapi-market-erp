import { canonicalToInput, parseQuantityInput } from './opening-quantity';

const FRAC = { name: 'Metre', allowsFractionalQuantity: true };
const INT = { name: 'Çuval', allowsFractionalQuantity: false };
const ok = (canonical: string) => ({ kind: 'ok', canonical });
const bad = (raw: string, unit = FRAC) => {
  const r = parseQuantityInput(raw, unit);
  expect(r.kind).toBe('error');
  return r.kind === 'error' ? r.message : '';
};

describe('parseQuantityInput: accepted', () => {
  it.each([
    ['12', FRAC, '12.000'],
    ['12', INT, '12.000'],
    ['35,5', FRAC, '35.500'],
    ['35.5', FRAC, '35.500'], // a dot not followed by exactly three digits is a decimal point
    ['0,5', FRAC, '0.500'],
    ['0,001', FRAC, '0.001'], // comma + three digits is a decimal
    ['1,25', FRAC, '1.250'],
    ['1.2', FRAC, '1.200'],
    ['007', INT, '7.000'], // leading zeros stripped
    ['000,5', FRAC, '0.500'],
    ['  42  ', INT, '42.000'], // trimmed
    ['999999999', INT, '999999999.000'],
    ['999999999,999', FRAC, '999999999.999'], // the maximum
    ['100000000', INT, '100000000.000'],
    ['1200', INT, '1200.000'],
    ['5,10', FRAC, '5.100'],
  ])('%s (%s) -> %s', (raw, unit, canonical) => {
    expect(parseQuantityInput(raw, unit)).toEqual(ok(canonical));
  });

  it('empty and whitespace-only mean "not opened"', () => {
    expect(parseQuantityInput('', FRAC)).toEqual({ kind: 'empty' });
    expect(parseQuantityInput('   ', INT)).toEqual({ kind: 'empty' });
  });
});

describe('parseQuantityInput: ambiguous dot', () => {
  it.each(['1.200', '1.000', '0.500', '12.345', '999.999', '1234567.123'])('%s is rejected for a fractional unit', (raw) => {
    expect(bad(raw, FRAC)).toBe('Nokta binlik ayırıcı mı, ondalık mı? 1200 ya da 1,2 yazın.');
  });

  it('is rejected for an integral unit with the unit named', () => {
    expect(bad('1.200', INT)).toBe('Tam sayı girin, nokta kullanmayın: 1200.');
  });

  it('only a dot followed by EXACTLY three digits is ambiguous', () => {
    expect(parseQuantityInput('1.20', FRAC).kind).toBe('ok');
    expect(bad('1.2000', FRAC)).toBe('En çok 3 ondalık basamak girilebilir.');
  });

  it('a comma followed by three digits is a plain decimal, not ambiguous', () => {
    expect(parseQuantityInput('1,200', FRAC)).toEqual(ok('1.200'));
  });
});

describe('parseQuantityInput: zero', () => {
  it.each(['0', '00', '0,0', '0,00', '0,000', '000'])('%s -> leave it empty', (raw) => {
    expect(bad(raw, FRAC)).toBe('Sıfırdan büyük girin; yoksa boş bırakın.');
  });

  it('zero wins over the fraction rule on an integral unit; non-zero fraction still reports the fraction', () => {
    expect(bad('0,0', INT)).toBe('Sıfırdan büyük girin; yoksa boş bırakın.');
    expect(bad('0,5', INT)).toBe('Çuval kesirli olamaz. Tam sayı girin.');
  });
});

describe('parseQuantityInput: integral units', () => {
  it.each(['12,5', '12,0', '1,000', '3.5', '0,001'])('%s is rejected', (raw) => {
    expect(bad(raw, INT)).toBe('Çuval kesirli olamaz. Tam sayı girin.');
  });
});

describe('parseQuantityInput: bounds and malformed input', () => {
  it.each(['1000000000', '1000000000,5', '99999999999', '0001000000000'])('%s exceeds 999.999.999,999', (raw) => {
    expect(bad(raw, FRAC)).toBe('En çok 999.999.999,999 girilebilir.');
  });

  it('leading zeros do not count towards the digit limit', () => {
    expect(parseQuantityInput('0000000012', INT)).toEqual(ok('12.000'));
  });

  it.each(['abc', '-5', '+5', '1,2,3', '1.2.3', ',5', '.5', '5,', '5.', '1 000', '1e3', '١٢', '12 kg', '1,2.3', '--', '1.200,5', '0x10'])(
    '%s is not a quantity',
    (raw) => {
      expect(bad(raw, FRAC)).toBe('Geçerli bir miktar girin (örn. 12 ya da 12,5).');
    },
  );

  it('more than three decimals', () => {
    expect(bad('1,2345', FRAC)).toBe('En çok 3 ondalık basamak girilebilir.');
    expect(bad('0,0001', FRAC)).toBe('En çok 3 ondalık basamak girilebilir.');
  });

  it('never loses precision beyond a double: 9 digits + 3 decimals stay exact', () => {
    expect(parseQuantityInput('123456789,123', FRAC)).toEqual(ok('123456789.123'));
  });
});

describe('canonicalToInput', () => {
  it.each([
    ['35.500', '35,5'],
    ['12.000', '12'],
    ['0.050', '0,05'],
    ['0.001', '0,001'],
    ['1200.000', '1200'],
    ['999999999.999', '999999999,999'],
    ['007.500', '7,5'],
    ['not canonical', 'not canonical'],
  ])('%s -> %s', (canonical, text) => {
    expect(canonicalToInput(canonical)).toBe(text);
  });

  it('round-trips through the parser', () => {
    for (const canonical of ['35.500', '12.000', '0.001', '999999999.999', '1200.000']) {
      expect(parseQuantityInput(canonicalToInput(canonical), FRAC)).toEqual(ok(canonical));
    }
  });
});
