import { TestBed } from '@angular/core/testing';
import { parseQuantityInput } from '../requests/status';
import { KeypadComponent, applyKey } from './keypad';

// jsdom only: NOT device verification (VoiceOver, Switch Control, Full Keyboard Access are checked at the device gate).
describe('applyKey', () => {
  it('appends digits, replaces a lone 0, backspace and C', () => {
    expect(applyKey('', '4', false, 10)).toBe('4');
    expect(applyKey('4', '2', false, 10)).toBe('42');
    expect(applyKey('0', '7', false, 10)).toBe('7');
    expect(applyKey('42', 'B', false, 10)).toBe('4');
    expect(applyKey('', 'B', false, 10)).toBe('');
    expect(applyKey('42', 'C', false, 10)).toBe('');
  });
  it('respects max length', () => {
    expect(applyKey('1234567890', '1', false, 10)).toBe('1234567890');
    expect(applyKey('123456789', '1', false, 10)).toBe('1234567891');
  });
  it('decimal comma only where the unit allows fractions, once, with a leading 0', () => {
    expect(applyKey('12', ',', false, 13)).toBe('12');
    expect(applyKey('12', ',', true, 13)).toBe('12,');
    expect(applyKey('12,5', ',', true, 13)).toBe('12,5');
    expect(applyKey('', ',', true, 13)).toBe('0,');
  });
  it('caps decimals at 3 so keypad output always parses', () => {
    expect(applyKey('2,12', '5', true, 13)).toBe('2,125');
    expect(applyKey('2,125', '9', true, 13)).toBe('2,125');
    expect(parseQuantityInput(applyKey('2,125', '9', true, 13))).toBe('2.125');
    expect(applyKey('2,125', 'B', true, 13)).toBe('2,12');
  });
});

describe('KeypadComponent', () => {
  async function setup(inputs: Record<string, unknown> = {}) {
    const f = TestBed.createComponent(KeypadComponent);
    for (const [k, v] of Object.entries(inputs)) f.componentRef.setInput(k, v);
    const values: string[] = [];
    let actions = 0;
    f.componentInstance.valueChange.subscribe((v) => values.push(v));
    f.componentInstance.action.subscribe(() => actions++);
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    const key = (name: string) =>
      [...el.querySelectorAll<HTMLButtonElement>('.kp button')].find((b) => b.getAttribute('aria-label') === name || b.textContent?.trim() === name);
    return { f, el, key, values, actions: () => actions };
  }

  it('digits, backspace and C emit the next value from the bound one', async () => {
    const { f, key, values } = await setup({ value: '12' });
    key('3')!.click();
    key('Sil')!.click();
    key('Temizle')!.click();
    expect(values).toEqual(['123', '1', '']);
    f.componentRef.setInput('value', '1234567890');
    f.detectChanges();
    key('5')!.click();
    expect(values).toHaveLength(3); // max length 10 reached: nothing emitted
  });

  it('shows "," instead of C only for fractional units', async () => {
    const a = await setup();
    expect(a.key('Ondalık virgül')).toBeUndefined();
    expect(a.key('Temizle')).toBeDefined();
    TestBed.resetTestingModule();
    const b = await setup({ fraction: true, value: '2', maxLength: 13 });
    expect(b.key('Temizle')).toBeUndefined();
    b.key('Ondalık virgül')!.click();
    expect(b.values).toEqual(['2,']);
  });

  it('keys are named buttons that never take focus from the field on touch', async () => {
    const { el } = await setup();
    const keys = [...el.querySelectorAll<HTMLButtonElement>('.kp button')];
    expect(keys).toHaveLength(12);
    expect(keys.every((b) => b.type === 'button' && (b.textContent?.trim() || b.getAttribute('aria-label')))).toBe(true);
    const down = new Event('pointerdown', { cancelable: true });
    keys[0].dispatchEvent(down);
    expect(down.defaultPrevented).toBe(true);
  });

  it('action key: label and value, emits, disabled state, absent without a label', async () => {
    const { f, el, actions } = await setup({ actionLabel: 'Kaydet', actionValue: '12' });
    const act = el.querySelector<HTMLButtonElement>('button.act')!;
    expect(act.textContent?.replace(/\s+/g, ' ').trim()).toBe('Kaydet 12');
    act.click();
    expect(actions()).toBe(1);
    f.componentRef.setInput('actionDisabled', true);
    f.detectChanges();
    expect(act.disabled).toBe(true);
    f.componentRef.setInput('actionLabel', '');
    f.detectChanges();
    expect(el.querySelector('button.act')).toBeNull();
  });

  it('disabled keys emit nothing', async () => {
    const { key, values } = await setup({ disabled: true });
    expect(key('1')!.disabled).toBe(true);
    key('1')!.click();
    expect(values).toEqual([]);
  });
});
