import { unsavedGuard } from './app.routes';

describe('unsavedGuard', () => {
  const run = (hasUnsaved: boolean) => (unsavedGuard as unknown as (c: { hasUnsaved(): boolean }) => Promise<boolean>)({ hasUnsaved: () => hasUnsaved });

  it('allows leaving without asking when nothing is unsaved', async () => {
    const confirm = vi.spyOn(window, 'confirm');
    expect(await run(false)).toBe(true);
    expect(confirm).not.toHaveBeenCalled();
    confirm.mockRestore();
  });

  it('asks and follows the answer when edits are unsaved', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true);
    expect(await run(true)).toBe(false);
    expect(await run(true)).toBe(true);
    confirm.mockRestore();
  });
});
