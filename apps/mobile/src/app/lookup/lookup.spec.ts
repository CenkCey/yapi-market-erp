import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ApiClient } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { RecentVariantsService } from '../core/recent-variants';
import { LookupComponent } from './lookup';

// Fakes only (fake ApiClient, spied Router): NOT device/simulator verification.
async function setup() {
  const getVariant = vi.fn();
  TestBed.configureTestingModule({
    imports: [LookupComponent],
    providers: [provideRouter([]), { provide: ApiClient, useValue: { getVariant } }],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(LookupComponent);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const input = el.querySelector('input') as HTMLInputElement;
  async function submit(text: string) {
    input.value = text;
    input.dispatchEvent(new Event('input'));
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await fixture.whenStable();
    fixture.detectChanges();
  }
  return { fixture, el, input, submit, navigate, getVariant };
}

describe('LookupComponent', () => {
  it('uses a real input driven by the in-app keypad (no OS keyboard) and has no camera/scan UI', async () => {
    const { el, input } = await setup();
    expect(input.getAttribute('inputmode')).toBe('none');
    expect(el.querySelector('label[for=variantId]')).not.toBeNull();
    expect(el.querySelector('input[type=file], video, canvas')).toBeNull();
    expect(el.textContent?.toLowerCase()).not.toMatch(/barkod|qr|kamera/);
  });

  it('invalid input (empty, non-numeric, zero, overflow) sends no request, does not navigate, shows inline error', async () => {
    const { el, submit, navigate, getVariant } = await setup();
    for (const bad of ['', 'abc', '12a', '0', '-5', '2147483648', '99999999999999999999']) {
      await submit(bad);
      expect(el.textContent).toContain('Geçerli bir VariantId');
    }
    expect(getVariant).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('valid VariantId (trimmed, upper bound included) navigates to the detail route', async () => {
    const { submit, navigate } = await setup();
    await submit(' 42 ');
    expect(navigate).toHaveBeenLastCalledWith(['/urun', 42]);
    await submit('2147483647');
    expect(navigate).toHaveBeenLastCalledWith(['/urun', 2147483647]);
  });

  it('editing the field clears a stale error', async () => {
    const { fixture, el, input, submit } = await setup();
    await submit('abc');
    expect(el.textContent).toContain('Geçerli bir VariantId');
    input.value = '1';
    input.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    fixture.detectChanges();
    expect(el.textContent).not.toContain('Geçerli bir VariantId');
  });

  it('keypad digits fill the field and Sorgula opens the detail', async () => {
    const { fixture, el, navigate } = await setup();
    const key = (n: string) => [...el.querySelectorAll('app-keypad button')].find((b) => b.textContent?.trim() === n) as HTMLButtonElement;
    key('4').click();
    fixture.detectChanges();
    key('2').click();
    fixture.detectChanges();
    await fixture.whenStable();
    expect((el.querySelector('#variantId') as HTMLInputElement).value).toBe('42');
    [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('Sorgula'))!.click();
    await fixture.whenStable();
    expect(navigate).toHaveBeenLastCalledWith(['/urun', 42]);
  });

  it('logout lives on Home; it stays here only for a user without Home (no Stock.Read)', async () => {
    const { fixture, el } = await setup();
    const session = TestBed.inject(SessionService);
    const logout = vi.spyOn(session, 'logout').mockResolvedValue();
    expect(el.querySelector('button.logout')).toBeNull();
    const menuBtn = el.querySelector('button.menu-btn') as HTMLButtonElement;
    menuBtn.click();
    fixture.detectChanges();
    expect(menuBtn.getAttribute('aria-expanded')).toBe('true');
    expect(el.querySelectorAll('[role="radiogroup"] [role="radio"]').length).toBe(3);
    (el.querySelector('button.logout') as HTMLButtonElement).click();
    await fixture.whenStable();
    expect(logout).toHaveBeenCalled();
    (session as unknown as { userSignal: { set(v: unknown): void } }).userSignal.set({ userId: '1', userName: 'a', displayName: 'A', roles: [], permissions: ['Stock.Read', 'Catalog.Read'], mustChangePassword: false });
    fixture.detectChanges();
    expect(el.querySelector('button.menu-btn')).toBeNull();
  });

  it('recent chips are memory only: newest first, max 8, deduped, no storage writes, cleared with Temizle', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    const { fixture, el, navigate } = await setup();
    const recent = TestBed.inject(RecentVariantsService);
    for (let i = 1; i <= 10; i++) recent.add(i);
    recent.add(5);
    fixture.detectChanges();
    const chips = Array.from(el.querySelectorAll('button.chip')).map((c) => c.textContent?.trim());
    expect(chips).toEqual(['5', '10', '9', '8', '7', '6', '4', '3']);
    (el.querySelector('button.chip') as HTMLButtonElement).click();
    expect(navigate).toHaveBeenCalledWith(['/urun', 5]);
    (el.querySelector('button.clear') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(el.querySelector('button.chip')).toBeNull();
    expect(setItem).not.toHaveBeenCalled();
    expect(JSON.stringify(localStorage) + JSON.stringify(sessionStorage)).not.toContain('recent');
  });
});
